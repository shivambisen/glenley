using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.ProjectCommands))]

namespace CarsonCore
{
    /// <summary>
    /// Stage 13 — the project model: one building organised as a HOST/coordinator DWG plus one DWG
    /// per floor and shared component DWGs, linked by xref and described by a JSON manifest (mirrored
    /// in the NOD). CCPROJECT creates/opens the project; CCFLOOR binds a level to its floor file and
    /// xrefs it into the host; CCXCOMP splits a shared component (stair-core, lift-core, grid …) into
    /// its own file and xrefs it into the floors that use it; CCSYNC reconciles the manifest against
    /// the xrefs actually present.
    /// </summary>
    public class ProjectCommands
    {
        private static Document Doc => Application.DocumentManager.MdiActiveDocument;

        // ---- CCPROJECT: create/open the project (host DWG + manifest) ----

        [CommandMethod("CCPROJECT")]
        public void CcProject()
        {
            Editor ed = Doc.Editor;
            Database hostDb = Doc.Database;
            if (ProjectModel.ProjectDir(hostDb) == null)
            {
                ed.WriteMessage("\nSave the drawing first — the project lives in the host DWG's folder.");
                return;
            }

            ProjectManifest m = Txn.Run((tr, db) => ProjectModel.Load(tr, db));
            if (m == null)
            {
                string defName = Path.GetFileNameWithoutExtension(hostDb.Filename);
                PromptResult nr = ed.GetString($"\nProject name <{defName}>: ");
                if (nr.Status != PromptStatus.OK && nr.Status != PromptStatus.None) return;
                string name = nr.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(nr.StringResult)
                    ? nr.StringResult.Trim() : defName;
                m = new ProjectManifest { Project = name, Host = Path.GetFileName(hostDb.Filename) };
                Txn.Run((tr, db) => ProjectModel.Save(tr, db, m));
                ed.WriteMessage($"\nProject '{name}' created — manifest " +
                                $"{Path.GetFileName(ProjectModel.ManifestPath(hostDb))} (+ NOD mirror)." +
                                "\nAdd floors with CCFLOOR, shared components with CCXCOMP.");
                return;
            }

            Txn.Run((tr, db) => ProjectModel.Save(tr, db, m));   // opening refreshes both mirrors (JSON ↔ NOD)
            Print(ed, m);
        }

        // ---- CCFLOOR: add a floor file bound to a level ----

        [CommandMethod("CCFLOOR")]
        public void CcFloor()
        {
            Editor ed = Doc.Editor;
            Database hostDb = Doc.Database;
            ProjectManifest m = Txn.Run((tr, db) => ProjectModel.Load(tr, db));
            if (m == null) { ed.WriteMessage("\nNo project here — run CCPROJECT first."); return; }

            List<Level> levels = Txn.Run((tr, db) => BuildingModel.Load(tr, db));
            int defIndex = levels.Count == 0 ? 0 : levels.Max(l => l.Index) + 1;
            var io = new PromptIntegerOptions($"\nFloor level index <{defIndex}>: ")
            { DefaultValue = defIndex, UseDefaultValue = true };
            PromptIntegerResult ir = ed.GetInteger(io);
            if (ir.Status != PromptStatus.OK) return;
            int index = ir.Value;

            Level lvl = levels.FirstOrDefault(l => l.Index == index);
            if (lvl == null)
            {
                // Same defaults as CCLEVEL: FFL stacks on the level below.
                Level below = levels.Where(l => l.Index < index).OrderByDescending(l => l.Index).FirstOrDefault();
                string defName = index == 0 ? "Ground" : $"Level {index}";
                PromptResult nr = ed.GetString($"\nLevel name <{defName}>: ");
                if (nr.Status != PromptStatus.OK && nr.Status != PromptStatus.None) return;
                string name = nr.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(nr.StringResult)
                    ? nr.StringResult.Trim() : defName;
                double defFfl = below != null ? below.FFL + below.Height : 0.0;
                if (!GetDouble(ed, "FFL (real elevation)", defFfl, true, out double ffl)) return;
                if (!GetDouble(ed, "Floor-to-floor height", Config.FloorToFloorHeight, false, out double height)) return;
                if (!GetDouble(ed, "Slab thickness", 150.0, false, out double slab)) return;
                lvl = new Level { Index = index, Name = name, FFL = ffl, Height = height, SlabThickness = slab };
            }

            string defFile = $"{San(m.Project)}-L{index}.dwg";
            if (!GetFile(ed, "Floor file", defFile, out string file)) return;
            string abs = ProjectModel.Resolve(hostDb, file);
            if (abs == null) { ed.WriteMessage("\nCould not resolve the floor file path."); return; }

            bool created = false;
            if (!File.Exists(abs)) { ProjectModel.CreateEmptyDwg(abs); created = true; }

            // Where the floor displays in the host: the existing xref insertion when already attached,
            // else a picked point (each floor gets its own clear spot, like Stage-12A side-by-side plans).
            bool attached = false;
            var existing = new Vector3d(0, 0, 0);
            Txn.Run((tr, db) =>
            {
                attached = ProjectModel.XrefOffset(tr, db, file, out Vector3d off);
                existing = off;
            });
            Point3d insert;
            if (attached)
            {
                insert = Point3d.Origin + existing;
                ed.WriteMessage($"\n{file} is already xref'd at ({insert.X:0},{insert.Y:0}) — reusing that spot.");
            }
            else
            {
                PromptPointResult pp = ed.GetPoint("\nWhere to place this floor's xref in the host (clear area): ");
                if (pp.Status != PromptStatus.OK) return;
                insert = new Point3d(pp.Value.X, pp.Value.Y, 0);
            }

            // Bind the level to its file. From now on the plan origin is in the FILE's coordinates —
            // the floor plan is drawn around (0,0) in that file. Rebinding to the same file keeps
            // whatever origin was already registered.
            if (!string.Equals(lvl.SourceFile, file, StringComparison.OrdinalIgnoreCase))
                lvl.PlanOrigin = Point3d.Origin;
            lvl.SourceFile = file;

            Txn.Run((tr, db) =>
            {
                BuildingModel.Upsert(tr, db, lvl);
                if (!attached)
                    ProjectModel.AttachIntoHost(tr, db, abs, insert);
                m.Floors.RemoveAll(f => f.Level == index);
                m.Floors.Add(new FloorEntry
                {
                    Level = index,
                    Name = lvl.Name,
                    File = file,
                    FFL = lvl.FFL,
                    Height = lvl.Height,
                    Insert = insert,
                });
                ProjectModel.Save(tr, db, m);
            });
            ed.WriteMessage($"\nFloor [{index}] '{lvl.Name}' -> {file}" +
                            (created ? " (new file — draw its plan around (0,0) in it and save)" : "") +
                            $", xref'd at ({insert.X:0},{insert.Y:0}). Manifest updated.");
        }

        // ---- CCXCOMP: define a shared component file + xref it into floors ----

        [CommandMethod("CCXCOMP", CommandFlags.UsePickSet)]
        public void CcXComp()
        {
            Editor ed = Doc.Editor;
            Database hostDb = Doc.Database;
            ProjectManifest m = Txn.Run((tr, db) => ProjectModel.Load(tr, db));
            if (m == null) { ed.WriteMessage("\nNo project here — run CCPROJECT first."); return; }
            List<Level> levels = Txn.Run((tr, db) => BuildingModel.Load(tr, db));

            PromptResult nr = ed.GetString("\nComponent name (e.g. stair-core / lift-core / grid): ");
            if (nr.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(nr.StringResult)) return;
            string name = San(nr.StringResult.Trim());

            ComponentEntry comp = m.Component(name);
            string defFile = comp?.File ?? $"{San(m.Project)}-{name}.dwg";
            if (!GetFile(ed, "Component file", defFile, out string file)) return;
            string abs = ProjectModel.Resolve(hostDb, file);
            if (abs == null) { ed.WriteMessage("\nCould not resolve the component file path."); return; }

            if (!File.Exists(abs))
            {
                // New component file: WBLOCK a selection out (base point → the file's origin, which
                // lands on each floor's plan origin), or start it empty to be drawn later.
                var pso = new PromptSelectionOptions
                { MessageForAdding = "\nSelect the component's entities (Enter for an empty file): " };
                PromptSelectionResult sr = ed.GetSelection(pso);
                if (sr.Status == PromptStatus.Cancel) return;
                if (sr.Status != PromptStatus.OK)
                {
                    ProjectModel.CreateEmptyDwg(abs);
                    ed.WriteMessage($"\n{file} created empty — draw the component around (0,0) in it.");
                }
                else
                {
                    PromptPointResult bp = ed.GetPoint("\nComponent base point (maps onto each floor's plan origin): ");
                    if (bp.Status != PromptStatus.OK) return;

                    ObjectId[] sel = sr.Value.GetObjectIds();

                    // Openings live as NOD records, which WBLOCK does not clone — carry the records of
                    // every selected wall master over, so a door in a stair-core wall still sections.
                    var wallIds = new HashSet<Guid>();
                    List<OpeningRecord> recs = null;
                    Txn.Run((tr, db) =>
                    {
                        foreach (ObjectId oid in sel)
                            if (tr.GetObject(oid, OpenMode.ForRead) is Entity ent
                                && WallXData.Marker(ent) == WallXData.AxisMarker
                                && WallXData.ReadAxis(ent, out Guid gid, out _, out _, out _))
                                wallIds.Add(gid);
                        recs = OpeningStore.LoadAll(tr, db).Where(o => wallIds.Contains(o.HostId)).ToList();
                    });

                    using (var outDb = new Database(true, true))
                    {
                        hostDb.Wblock(outDb, new ObjectIdCollection(sel), bp.Value, DuplicateRecordCloning.Ignore);
                        if (recs.Count > 0)
                            using (Transaction t = outDb.TransactionManager.StartTransaction())
                            {
                                foreach (OpeningRecord o in recs) OpeningStore.Save(t, outDb, o);
                                t.Commit();
                            }
                        outDb.SaveAs(abs, DwgVersion.Current);
                    }
                    ed.WriteMessage($"\n{file} written from {sel.Length} entities" +
                                    (recs.Count > 0 ? $" (+{recs.Count} opening record(s))" : "") + ".");

                    var ko = new PromptKeywordOptions("\nErase the originals (the floor xrefs carry the component now)? [Yes/No] <No>: ");
                    ko.Keywords.Add("Yes"); ko.Keywords.Add("No");
                    ko.Keywords.Default = "No"; ko.AllowNone = true;
                    PromptResult kr = ed.GetKeywords(ko);
                    if (kr.Status == PromptStatus.OK && kr.StringResult == "Yes")
                        Txn.Run((tr, db) =>
                        {
                            foreach (ObjectId oid in sel)
                                if (!oid.IsErased)
                                    ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();
                        });
                }
            }

            // Which floors use it — attach the xref into each floor FILE at that level's plan origin.
            var fileBound = levels.Where(l => !string.IsNullOrEmpty(l.SourceFile)).ToList();
            string defUse = comp != null && comp.UsedBy.Count > 0
                ? string.Join(",", comp.UsedBy)
                : string.Join(",", fileBound.Select(l => l.Index));
            PromptResult ur = ed.GetString($"\nAttach into floors — level indices, comma-separated <{defUse}>: ");
            if (ur.Status != PromptStatus.OK && ur.Status != PromptStatus.None) return;
            string useStr = ur.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(ur.StringResult)
                ? ur.StringResult.Trim() : defUse;
            var usedBy = new List<int>();
            foreach (string tok in useStr.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(tok, out int li) && !usedBy.Contains(li))
                    usedBy.Add(li);
            usedBy.Sort();

            int attachedCount = 0;
            foreach (int li in usedBy)
            {
                Level l = levels.FirstOrDefault(v => v.Index == li);
                if (l == null || string.IsNullOrEmpty(l.SourceFile))
                { ed.WriteMessage($"\n  level {li}: not a file-bound floor (CCFLOOR) — skipped."); continue; }
                string floorAbs = ProjectModel.Resolve(hostDb, l.SourceFile);
                if (floorAbs == null || !File.Exists(floorAbs))
                { ed.WriteMessage($"\n  level {li}: floor file '{l.SourceFile}' missing — skipped."); continue; }
                try
                {
                    if (ProjectModel.AttachIntoFile(floorAbs, abs, l.PlanOrigin))
                    { attachedCount++; ed.WriteMessage($"\n  level {li}: {name} xref'd into {l.SourceFile}."); }
                    else
                        ed.WriteMessage($"\n  level {li}: already attached in {l.SourceFile}.");
                }
                catch (System.Exception ex)
                { ed.WriteMessage($"\n  level {li}: attach failed — {ex.Message}"); }
            }

            Txn.Run((tr, db) =>
            {
                m.Components.RemoveAll(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
                m.Components.Add(new ComponentEntry { Name = name, File = file, UsedBy = usedBy });
                ProjectModel.Save(tr, db, m);
            });
            ed.WriteMessage($"\nComponent '{name}' -> {file}, attached into {attachedCount} floor file(s). " +
                            "Manifest updated. Reload the floor xrefs (XREF > Reload) to see it in the host.");
        }

        // ---- CCSYNC: reconcile manifest <-> actual xrefs ----

        /// <summary>Report = list every difference. Adopt = manifest ← drawing (record what is actually
        /// attached: inserts, component usage, level mirror). Restore = drawing ← manifest (re-attach
        /// the xrefs the manifest expects but the files lost).</summary>
        [CommandMethod("CCSYNC")]
        public void CcSync()
        {
            Editor ed = Doc.Editor;
            Database hostDb = Doc.Database;
            ProjectManifest m = Txn.Run((tr, db) => ProjectModel.Load(tr, db));
            if (m == null) { ed.WriteMessage("\nNo project here — run CCPROJECT first."); return; }

            var ko = new PromptKeywordOptions("\nReconcile how [Report/Adopt/Restore] <Report>: ");
            ko.Keywords.Add("Report"); ko.Keywords.Add("Adopt"); ko.Keywords.Add("Restore");
            ko.Keywords.Default = "Report"; ko.AllowNone = true;
            PromptResult kr = ed.GetKeywords(ko);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None) return;
            string mode = kr.Status == PromptStatus.OK ? kr.StringResult : "Report";
            bool adopt = mode == "Adopt", restore = mode == "Restore";

            List<Level> levels = Txn.Run((tr, db) => BuildingModel.Load(tr, db));
            List<ProjectModel.XrefInfo> hostXrefs = Txn.Run((tr, db) => ProjectModel.ListXrefs(tr, db));
            int issues = 0;
            bool dirty = false;

            // -- host: one xref per manifest floor --
            ed.WriteMessage($"\nHost '{m.Host}' — {m.Floors.Count} floor(s) expected:");
            var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FloorEntry f in m.Floors)
            {
                string abs = ProjectModel.Resolve(hostDb, f.File);
                ProjectModel.XrefInfo x = abs == null ? null : hostXrefs.FirstOrDefault(v =>
                    string.Equals(v.FullPath, abs, StringComparison.OrdinalIgnoreCase) && v.Inserts.Count > 0);
                if (x == null)
                {
                    issues++;
                    if (restore && abs != null && File.Exists(abs))
                    {
                        Txn.Run((tr, db) => ProjectModel.AttachIntoHost(tr, db, abs, f.Insert));
                        ed.WriteMessage($"\n  [RESTORED] L{f.Level} {f.File} re-attached at ({f.Insert.X:0},{f.Insert.Y:0}).");
                    }
                    else
                        ed.WriteMessage($"\n  [MISSING]  L{f.Level} {f.File} — xref not attached in the host" +
                                        (abs != null && File.Exists(abs) ? " (Restore re-attaches it)." : " and the file is gone."));
                    continue;
                }
                claimed.Add(x.FullPath);
                if ((x.Inserts[0] - f.Insert).Length > 1.0)
                {
                    issues++;
                    ed.WriteMessage($"\n  [MOVED]    L{f.Level} {f.File} sits at ({x.Inserts[0].X:0},{x.Inserts[0].Y:0}), " +
                                    $"manifest says ({f.Insert.X:0},{f.Insert.Y:0})" + (adopt ? " — adopted." : "."));
                    if (adopt) { f.Insert = x.Inserts[0]; dirty = true; }
                }
                else
                    ed.WriteMessage($"\n  [OK]       L{f.Level} {f.File} @ ({x.Inserts[0].X:0},{x.Inserts[0].Y:0})");
            }

            // Levels bound to a file the manifest doesn't list (e.g. bound via a restored backup).
            foreach (Level l in levels)
            {
                if (string.IsNullOrEmpty(l.SourceFile) || m.Floors.Any(f => f.Level == l.Index)) continue;
                issues++;
                ed.WriteMessage($"\n  [UNLISTED] level {l.Index} '{l.Name}' is bound to {l.SourceFile} " +
                                "but the manifest has no floor entry" + (adopt ? " — adopted." : "."));
                if (adopt)
                {
                    string abs = ProjectModel.Resolve(hostDb, l.SourceFile);
                    ProjectModel.XrefInfo x = abs == null ? null : hostXrefs.FirstOrDefault(v =>
                        string.Equals(v.FullPath, abs, StringComparison.OrdinalIgnoreCase) && v.Inserts.Count > 0);
                    m.Floors.Add(new FloorEntry
                    {
                        Level = l.Index,
                        Name = l.Name,
                        File = l.SourceFile,
                        FFL = l.FFL,
                        Height = l.Height,
                        Insert = x != null ? x.Inserts[0] : Point3d.Origin,
                    });
                    if (abs != null) claimed.Add(abs);
                    dirty = true;
                }
            }

            // Xrefs in the host that belong to nothing we track.
            var compPaths = new Dictionary<string, ComponentEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (ComponentEntry c in m.Components)
            {
                string abs = ProjectModel.Resolve(hostDb, c.File);
                if (abs != null) compPaths[abs] = c;
            }
            foreach (ProjectModel.XrefInfo x in hostXrefs)
                if (x.Inserts.Count > 0 && !claimed.Contains(x.FullPath) && !compPaths.ContainsKey(x.FullPath))
                {
                    issues++;
                    ed.WriteMessage($"\n  [EXTRA]    xref '{x.BlockName}' ({Path.GetFileName(x.FullPath)}) is not in " +
                                    "the manifest — bind it with CCFLOOR (a floor) or CCXCOMP (a component).");
                }

            // -- floors: component xrefs inside each floor file --
            foreach (FloorEntry f in m.Floors.ToList())
            {
                string abs = ProjectModel.Resolve(hostDb, f.File);
                if (abs == null || !File.Exists(abs))
                {
                    issues++;
                    ed.WriteMessage($"\n{f.File}: [MISSING] the floor file itself is gone from disk.");
                    continue;
                }
                List<ProjectModel.XrefInfo> inner;
                try { inner = ProjectModel.ListXrefsInFile(abs); }
                catch (System.Exception ex)
                { issues++; ed.WriteMessage($"\n{f.File}: unreadable — {ex.Message}"); continue; }

                ed.WriteMessage($"\n{f.File}:");
                Level lvl = levels.FirstOrDefault(l => l.Index == f.Level);
                var innerClaimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (ComponentEntry c in m.Components.Where(c => c.UsedBy.Contains(f.Level)).ToList())
                {
                    string cabs = ProjectModel.Resolve(hostDb, c.File);
                    ProjectModel.XrefInfo x = cabs == null ? null : inner.FirstOrDefault(v =>
                        string.Equals(v.FullPath, cabs, StringComparison.OrdinalIgnoreCase) && v.Inserts.Count > 0);
                    if (x != null)
                    {
                        innerClaimed.Add(x.FullPath);
                        ed.WriteMessage($"\n  [OK]      {c.Name}");
                        continue;
                    }
                    issues++;
                    if (restore && cabs != null && File.Exists(cabs))
                    {
                        try
                        {
                            ProjectModel.AttachIntoFile(abs, cabs, lvl?.PlanOrigin ?? Point3d.Origin);
                            ed.WriteMessage($"\n  [RESTORED] {c.Name} re-attached.");
                        }
                        catch (System.Exception ex)
                        { ed.WriteMessage($"\n  [MISSING] {c.Name} — restore failed: {ex.Message}"); }
                    }
                    else
                    {
                        ed.WriteMessage($"\n  [MISSING] {c.Name} — xref removed from this floor" +
                                        (adopt ? " — usage dropped from the manifest." : " (Restore re-attaches it)."));
                        if (adopt) { c.UsedBy.Remove(f.Level); dirty = true; }
                    }
                }
                foreach (ProjectModel.XrefInfo x in inner)
                {
                    if (innerClaimed.Contains(x.FullPath) || x.Inserts.Count == 0) continue;
                    issues++;
                    if (adopt)
                    {
                        if (compPaths.TryGetValue(x.FullPath, out ComponentEntry known))
                        {
                            if (!known.UsedBy.Contains(f.Level)) { known.UsedBy.Add(f.Level); known.UsedBy.Sort(); }
                            ed.WriteMessage($"\n  [ADOPTED] {known.Name} — manually attached xref recorded (usedBy += {f.Level}).");
                        }
                        else
                        {
                            var e = new ComponentEntry
                            {
                                Name = San(Path.GetFileNameWithoutExtension(x.FullPath)),
                                File = ProjectModel.RelativeToProject(hostDb, x.FullPath),
                                UsedBy = new List<int> { f.Level },
                            };
                            m.Components.Add(e);
                            compPaths[x.FullPath] = e;
                            ed.WriteMessage($"\n  [ADOPTED] {e.Name} — new component entry from a manually attached xref.");
                        }
                        dirty = true;
                    }
                    else
                        ed.WriteMessage($"\n  [EXTRA]   xref '{x.BlockName}' ({Path.GetFileName(x.FullPath)}) " +
                                        "not in the manifest (Adopt records it).");
                }
            }

            if (adopt || restore)
            {
                // The manifest mirrors the levels model — refresh names/heights while we're writing anyway.
                foreach (FloorEntry f in m.Floors)
                {
                    Level l = levels.FirstOrDefault(v => v.Index == f.Level);
                    if (l == null) continue;
                    if (f.Name != l.Name || Math.Abs(f.FFL - l.FFL) > 1e-6 || Math.Abs(f.Height - l.Height) > 1e-6)
                    { f.Name = l.Name; f.FFL = l.FFL; f.Height = l.Height; dirty = true; }
                }
                m.Components.RemoveAll(c => c.UsedBy.Count == 0);
                Txn.Run((tr, db) => ProjectModel.Save(tr, db, m));
                ed.WriteMessage(dirty || restore ? "\nManifest saved (JSON + NOD mirror)." : "\nNothing to change.");
            }

            ed.WriteMessage(issues == 0
                ? "\nCCSYNC: manifest and xrefs are in step."
                : $"\nCCSYNC: {issues} difference(s) — mode {mode}.");
        }

        // ---- CCOPEN: jump into the floor file under a picked point ----

        /// <summary>The project's answer to "edit this xref": pick inside a floor's xref in the host →
        /// its source DWG opens in its own tab, where every CC command works normally (walls, doors,
        /// windows, stairs…). CC commands cannot edit xref geometry in place — openings/stairs/rooms
        /// keep their records in the floor FILE's dictionaries and the heal engine runs per-file — so
        /// the file itself is where edits happen. With CCWATCH on, switching back to the host
        /// auto-saves the floor, auto-reloads its xref and rebuilds the stale sections.</summary>
        [CommandMethod("CCOPEN")]
        public void CcOpen()
        {
            Editor ed = Doc.Editor;
            List<Level> levels = Txn.Run((tr, db) => BuildingModel.Load(tr, db));
            if (!levels.Any(l => !string.IsNullOrEmpty(l.SourceFile)))
            {
                ed.WriteMessage("\nNo file-bound floors here — add them with CCFLOOR.");
                return;
            }

            PromptPointResult pp = ed.GetPoint("\nPick inside the floor plan to open: ");
            if (pp.Status != PromptStatus.OK) return;
            Point3d pick = pp.Value;

            // The floor xref under the pick: the smallest xref extents containing it, else the
            // nearest xref insertion (a still-empty floor has no extents to hit).
            string chosen = null;
            Txn.Run((tr, db) =>
            {
                var floorPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Level l in levels)
                    if (!string.IsNullOrEmpty(l.SourceFile))
                    {
                        string abs = ProjectModel.Resolve(db, l.SourceFile);
                        if (abs != null) floorPaths.Add(abs);
                    }

                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var msr = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                string containHit = null, nearHit = null;
                double bestArea = double.MaxValue, bestDist = double.MaxValue;
                foreach (ObjectId oid in msr)
                {
                    if (!(tr.GetObject(oid, OpenMode.ForRead) is BlockReference br)) continue;
                    if (!(tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord btr)
                        || !btr.IsFromExternalReference) continue;
                    string p = btr.PathName ?? "";
                    if (!Path.IsPathRooted(p))
                    {
                        string dir = ProjectModel.ProjectDir(db);
                        if (dir == null) continue;
                        p = Path.Combine(dir, p);
                    }
                    string full;
                    try { full = Path.GetFullPath(p); } catch { continue; }
                    if (!floorPaths.Contains(full)) continue;

                    try
                    {
                        Extents3d ex = br.GeometricExtents;
                        if (pick.X >= ex.MinPoint.X && pick.X <= ex.MaxPoint.X
                            && pick.Y >= ex.MinPoint.Y && pick.Y <= ex.MaxPoint.Y)
                        {
                            double area = (ex.MaxPoint.X - ex.MinPoint.X) * (ex.MaxPoint.Y - ex.MinPoint.Y);
                            if (area < bestArea) { bestArea = area; containHit = full; }
                        }
                    }
                    catch { }
                    double dist = br.Position.DistanceTo(pick);
                    if (dist < bestDist) { bestDist = dist; nearHit = full; }
                }
                chosen = containHit ?? nearHit;
            });

            if (chosen == null || !File.Exists(chosen))
            {
                ed.WriteMessage("\nNo floor xref found under/near the pick.");
                return;
            }

            // Already open? Just activate its tab. Otherwise open it — DEFERRED to the next idle,
            // because opening/switching documents needs the application context, not this command's.
            foreach (Document d in Application.DocumentManager)
            {
                string dPath = null;
                try { dPath = Path.GetFullPath(d.Database.Filename); } catch { }
                if (string.Equals(dPath, chosen, StringComparison.OrdinalIgnoreCase))
                {
                    pendingActivate = d;
                    Application.Idle += ActivateOnIdle;
                    ed.WriteMessage($"\n{Path.GetFileName(chosen)} is already open — switching to it.");
                    return;
                }
            }
            pendingOpen = chosen;
            Application.Idle += OpenOnIdle;
            ed.WriteMessage($"\nOpening {Path.GetFileName(chosen)} — edit there with any CC command; " +
                            "switching back to the host auto-saves and reloads (CCWATCH).");
        }

        private static string pendingOpen;
        private static Document pendingActivate;

        private static void OpenOnIdle(object sender, EventArgs e)
        {
            try { Application.Idle -= OpenOnIdle; } catch { }
            string path = pendingOpen;
            pendingOpen = null;
            if (path == null) return;
            try { Application.DocumentManager.Open(path, false); }
            catch (System.Exception ex)
            {
                try
                {
                    Application.DocumentManager.MdiActiveDocument?.Editor
                        .WriteMessage($"\n[project] open failed: {ex.Message}");
                }
                catch { }
            }
        }

        private static void ActivateOnIdle(object sender, EventArgs e)
        {
            try { Application.Idle -= ActivateOnIdle; } catch { }
            Document d = pendingActivate;
            pendingActivate = null;
            if (d == null) return;
            try { Application.DocumentManager.MdiActiveDocument = d; } catch { }
        }

        // ---- CCXEDIT / CCDONE: grip-edit a floor xref IN the host, saved back to its file ----
        // (CCEDIT was taken — it's the opening type/size editor in OpeningCommands.)

        /// <summary>Command-line entry into the seamless in-place edit (see <see cref="RefEditFlow"/>;
        /// DOUBLE-CLICKING the floor's plan does the same with no command at all). The floor is
        /// checked out in place — normal tools + UNDO work on its geometry — and ESC / double-click
        /// on empty space / CCDONE saves it back into the floor's DWG. For plain geometry edits; CC
        /// commands (walls/doors/rooms/furnish) already route into the floor file by themselves and
        /// are refused during the session.</summary>
        [CommandMethod("CCXEDIT")]
        public void CcXEdit()
        {
            Editor ed = Doc.Editor;
            if (ProjectEdit.InRefEdit())
            {
                ed.WriteMessage("\nA reference edit session is already open — ESC or CCDONE saves it first.");
                return;
            }

            var peo = new PromptEntityOptions("\nPick an object in the floor plan to edit in place: ");
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;

            string abs = Txn.Run((tr, db) => RefEditFlow.ResolveXref(tr, db, per.ObjectId));
            if (abs == null)
            {
                ed.WriteMessage("\nThat object lives in THIS drawing, not in an xref — edit it normally " +
                                "(the watcher pushes it into the floor file underneath, if any).");
                return;
            }
            RefEditFlow.Begin(abs, per.PickedPoint);   // runs on the next idle (application context)
        }

        /// <summary>Finish the in-place session: saves the edits back into the floor's DWG (REFCLOSE
        /// Save, confirm alert auto-OK'd). ESC or double-click on empty space does the same. The
        /// watcher then reloads the xref and rebuilds stale sections.</summary>
        [CommandMethod("CCDONE")]
        public void CcDone()
        {
            if (!ProjectEdit.InRefEdit())
            {
                Doc.Editor.WriteMessage("\nNo in-place edit session is open — double-click a floor plan " +
                                        "(or CCXEDIT) to start one.");
                return;
            }
            RefEditFlow.QueueClose();
        }

        // ---- CCPUSH: migrate host geometry drawn over floor xrefs into their floor files ----

        /// <summary>Push every Glenley entity drawn in THIS drawing on top of a floor's xref into that
        /// floor's FILE (translated to file coordinates, opening/stair/room/component records carried,
        /// healed there, saved) and erase the host copies — the xref reload then shows the identical
        /// geometry living where it belongs. This also runs automatically after host commands while
        /// CCWATCH is on; the command is the manual/explicit trigger.</summary>
        [CommandMethod("CCPUSH")]
        public void CcPush()
        {
            Editor ed = Doc.Editor;
            ProjectManifest m = Txn.Run((tr, db) => ProjectModel.Load(tr, db));
            if (m == null) { ed.WriteMessage("\nNo project here — run CCPROJECT first."); return; }
            int n = ProjectPush.PushAll(Doc);
            ed.WriteMessage(n > 0
                ? $"\nCCPUSH: {n} entity(ies) migrated into their floor files (records carried, files saved)."
                : "\nCCPUSH: nothing to push — no Glenley geometry sits over a floor xref.");
        }

        // ---- CCWATCH: toggle the project automation ----

        /// <summary>The Stage-13 automation switch: auto-save a modified floor/component tab when you
        /// switch away from it, auto-reload the host's xrefs when a project file changes on disk, and
        /// auto-regenerate the sections that went stale. On by default; Off returns to the manual
        /// save + XREF-Reload workflow.</summary>
        [CommandMethod("CCWATCH")]
        public void CcWatch()
        {
            Editor ed = Doc.Editor;
            var ko = new PromptKeywordOptions("\nProject automation [On/Off/Status] <Status>: ");
            ko.Keywords.Add("On"); ko.Keywords.Add("Off"); ko.Keywords.Add("Status");
            ko.Keywords.Default = "Status"; ko.AllowNone = true;
            PromptResult kr = ed.GetKeywords(ko);
            if (kr.Status != PromptStatus.OK && kr.Status != PromptStatus.None) return;
            string mode = kr.Status == PromptStatus.OK ? kr.StringResult : "Status";

            if (mode == "On") ProjectWatcher.SetEnabled(true);
            else if (mode == "Off") ProjectWatcher.SetEnabled(false);
            ProjectWatcher.Report(ed);
        }

        // ---- helpers ----

        private static void Print(Editor ed, ProjectManifest m)
        {
            ed.WriteMessage($"\nProject '{m.Project}' — host {m.Host}, {m.Floors.Count} floor file(s), " +
                            $"{m.Components.Count} component(s):");
            foreach (FloorEntry f in m.Floors)
                ed.WriteMessage($"\n  floor [{f.Level}] {f.Name,-10} -> {f.File}  FFL {f.FFL:0}  h {f.Height:0}  " +
                                $"@ ({f.Insert.X:0},{f.Insert.Y:0})");
            foreach (ComponentEntry c in m.Components)
                ed.WriteMessage($"\n  comp  {c.Name,-12} -> {c.File}  used by level(s) {string.Join(",", c.UsedBy)}");
            ed.WriteMessage("\nCCFLOOR adds a floor, CCXCOMP a shared component, CCSYNC reconciles xrefs.");
        }

        /// <summary>File-name-safe form of a project/component name.</summary>
        private static string San(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-');
            return sb.Length == 0 ? "project" : sb.ToString();
        }

        private static bool GetFile(Editor ed, string msg, string def, out string file)
        {
            file = def;
            PromptResult r = ed.GetString($"\n{msg} <{def}>: ");
            if (r.Status != PromptStatus.OK && r.Status != PromptStatus.None) return false;
            if (r.Status == PromptStatus.OK && !string.IsNullOrWhiteSpace(r.StringResult))
                file = r.StringResult.Trim();
            if (!file.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)) file += ".dwg";
            return true;
        }

        private static bool GetDouble(Editor ed, string msg, double def, bool allowNeg, out double value)
        {
            var o = new PromptDoubleOptions($"\n{msg} <{def:0.#}>: ")
            { DefaultValue = def, UseDefaultValue = true, AllowNegative = allowNeg, AllowZero = true };
            PromptDoubleResult r = ed.GetDouble(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }
    }
}
