# Glenley Core

An AutoCAD plugin for YQArch-style architectural drafting (metric / millimetres).

- **Target:** .NET Framework 4.8, x64
- **AutoCAD:** 2024 (managed API: `AcMgd`, `AcCoreMgd`, `AcDbMgd`)
- On load it writes `Glenley Core loaded` to the editor.

## Commands

| Command | What it does |
|---------|--------------|
| `CCPING` | Liveness check → `Glenley Core alive`. |
| `CCTESTLAYERS` | Ensure the standard layers exist (idempotent, non-clobbering). |
| `CCGRID` | Draw a structural axis grid: numbered verticals (1,2,3…), lettered horizontals (A,B,C…), bubble tags, on the `AXIS` layer. Walls/columns OSNAP to intersections. |
| `CCWALL` | Draw a wall. Options at the start prompt: `Width` (presets **200 / 150** + free value), `Exterior`/`Interior` (layer role), `Hatch` (poché flag). Pick points polyline-style; Enter to finish. The centerline you pick is the editable **master**; the double-line faces are generated from it. |
| `CCWALLINFO` | Pick a wall centerline (or a column) → print its stored width + centerline / column params. |
| `CCWALLHEAL` | Force a re-clean of every wall (manual fallback + test hook). |
| `CCCOL` | Place a column (Rectangular/Round, size from prompts) on `COLS`, optional poché. Walls read cleanly around it. |
| `CCWALLEXPLODE` | Strip the Glenley data from selected entities → plain, non-reactive geometry (opt-in, one-way). |
| `CCDOOR` / `CCWINDOW` | Place a procedural door/window: pick a point on a wall, width, then type. Breaks the wall and draws the symbol on `A-DOOR` / `A-GLAZ`. |
| `CCSWAP` | Pick an opening → dialog of its family's types (or command-line keyword) → regenerate in place keeping host/position/size. Also on right-click of an opening. |
| `CCWIDTH` / `CCFLIP` | Change an opening's width / cycle its hand+swing; wall + symbol re-cut. |
| `CCMOVEX` / `CCCOPYX` / `CCMIRRORX` / `CCDEL` | Repair-aware move / copy / mirror / delete — the old host heals and the new position is cut. |
| `CCSTAIR` | Prompt H / W → solve riser/tread (Blondel, prints R/T/N + warnings) → **click CORNERS** (footprint edge, not centre) with a live ghost (treads, arrows, **live step count**, double-line railings). First flight locks parallel to a nearby wall; keep clicking turning points and steps continue as more flights with a **landing at each corner**; Enter to finish. `[Side]` flips the width side, `[Rail]` cycles railing (None/Left/Right/Both/Auto — Auto = open/non-wall side). |
| *(double-click a stair)* | Opens a property editor — floor-to-floor height, width, railing mode, flip side — with a live N/R/T readout + section preview; regenerates in place. Also on right-click. |
| `CCSTAIRSEC` | Draw the **folded switchback section** straight from the stair's stored **developed profile** (the single source of truth, so the section can't drift from the plan): flights stack at their real heights, each climbing the opposite way, with the headroom void between them, concrete poché and a total-height dimension. Flights vs landings are classified from the path; the risers that don't fit the straight flights become a **split landing**'s intermediate steps (**lower slab → steps → upper slab**), so a staggered mid-landing reads correctly instead of collapsing to one flat slab — draw the flights ~*N* steps short to get an *N*-step split. The detected profile (e.g. `Flight 8 -> Landing(split: 2 steps) -> Flight 7`) is echoed to the command line. |
| `CCSTAIRSPLIT` | Set (or clear) a **split / staggered landing** on a stair: pick the stair, enter the number of **intermediate steps** at the mid-landing → the section becomes *first flight → lower landing slab → those steps up → upper landing slab → second flight from the higher slab*. The count is the design intent (a flat plan footprint can't convey it), so it's typed here and written into the stair's profile. Works on the existing stair (no redraw) and survives property edits; re-run `CCSTAIRSEC` to redraw. `0` = flat landing. |
| `CCSTAIRNUM` | Auto-number every step along the flight path from the stored riser count. |
| `CCHATCH` | Pick a point inside a closed area (wall poché, room, material) → fill on `A-HATCH`; pattern (ANSI31 / Solid / Net / Concrete / Other) + scale. The stair section auto-hatches its poché. |
| `CCDIM` | Aligned dimension between picked points; keeps chaining for a continuous string. On `A-DIMS`, scaled from `Config.AnnotationScale`. |
| `CCTAG` | Leader + text on `A-ANNO`. |
| `CCCALLOUT` | Detail callout bubble (circle + detail/sheet) with a leader, on `A-ANNO`. |
| `CCSCHED` | **Door / window / stair schedules counted from the model** — scans the stored CC objects, groups identical types, tallies counts, and draws AutoCAD tables. **Auto-updates** as you add/edit/delete doors, windows or stairs (re-tallied in place). **Deleting sticks**: erase the tables (or `delete_objects kind:"schedule"`) and the auto-refresh anchor is forgotten — nothing re-creates them until you run CCSCHED again; moving the stack re-anchors the refresh to where you put it. |
| `CCSHEETS` | **Publish a plot-ready sheet set** into a NEW dwg beside the drawing (`<drawing>-sheets.dwg`): a cover sheet (project title + sheet index), one titled plan sheet per floor (the plan **xref'd** in through a locked viewport at a standard scale), and a schedules sheet (door/window/stair/room tables). Generic title block on every sheet — each field (PROJECT, CLIENT, SCALE, DATE, DRAWN BY, SHEET NO) is an **editable text placeholder**. The drawing itself is untouched; re-running regenerates the sheet file (a non-Glenley file at that path is never overwritten). Also the `export_sheets` AI tool. |
| `CCPLACE` | Place a furnishing **component** by role (bed-double, sofa, wc, car…): resolves the role to the best catalog entry (**learned preset first, procedural fallback**), pick insertion point + rotation, draws the plan symbol on its furniture layer. |
| `CCPRESETIMPORT` | Learn a **single preset block** into the catalog — pick an existing named block *or* a `.dwg/.dxf` file → **measures its footprint** → routes it to a role. `CCPLACE`/furnishing then prefer it over the procedural symbol. |
| `CCLIBIMPORT` | **Batch-import a whole block library** (`File` = a `.dwg/.dxf`; `Current` = the open drawing). Every block is **auto-routed by name** to a role (sofa, wc, bed, car, sink, hob/cooktop, fridge, wardrobe…), its footprint measured, and registered as a learned preset. Plan symbols only — elevations, doors, stairs and annotation are skipped (drawn by their own tools). A `File` import is **remembered machine-wide** (Stage 32): every later furnish/generate in any drawing auto-loads the library's presets. |
| `CCPRESETROT` | **Teach a learned preset which way it faces** (Stage 32): pick a placed preset → its block turns a quarter (90°) — the correction **persists with the preset** (every future placement in every drawing) and all placed instances redraw. Run again for further quarter turns. Procedural symbols never need it (they follow the back-to-wall convention). |
| `CCLIBREPORT` | Dry-run of the auto-router over the current drawing's blocks — prints where each block *would* route (by role) and what's skipped, **without importing**. |
| `CCCOMPONENTS` | List every component role, its procedural footprint + placement hint, and whether a learned preset is routed to it (★). |
| `CCROOM` | Pick a point inside an enclosed space → traces the closed loop of CC walls around it → creates a **Room** (boundary polygon on `A-AREA`, optional name + type, and the openings on its boundary). |
| `CCAREA` | Pick inside a room → place/refresh its **area + name/type tag** on `A-ANNO`. Re-running updates it. |
| `CCROOMTYPE` | Pick inside a room → set its **building type + room type** from the taxonomy (written into the room's data); prints the resolved furnishing template. |
| `CCTEMPLATE` | Dump a room type's **furnishing template** (component + placement-rule list); Enter with no type lists all templates and validates that every component resolves to a catalog entry. |
| `CCLEVEL` | Define/edit a building **level**: index, name, FFL (real elevation), floor-to-floor height, slab thickness. FFL defaults to stacking on the level below. |
| `CCBUILDING` | Register a level's **plan origin** (pick the base point of that floor's plan). Give typical floors the *same* origin to share one plan; distinct floors get distinct origins. |
| `CCBUILDINGINFO` | Dump the building (each level's FFL / height / slab / soffit / origin) and map a picked plan point to its **building Z** per level. |
| `CCBEAM` | Draw a **beam** along a path at a level (width + depth). Dashed double-line on `S-BEAM`; stores level + depth so its bottom level is derivable. |
| `CCSLAB` | Draw a floor **slab** boundary at a level with thickness on `S-SLAB`. |
| `CCPLINTH` / `CCPARAPET` | Slab-like **plinth/foundation** (`S-FNDN`) and **parapet/terrace** (`S-PARAPET`) bands, each with their own level + thickness/height. |
| `CCSTRUCTINFO` | Read back a structural object: its marker, level (name + FFL), and derived levels (beam bottom / slab soffit / parapet top). |
| `CCSECTION` | Pick a **cut line** in a reference plan + a placement point → generate a **combined full-height section** across all levels: walls/columns poché where cut, beams solid-black at slabs, slab/roof bands, stair stepped between FFLs, doors/windows at sill/head, plinth + earth hatch + parapet. **Intermediate floor slabs are synthesised on the envelope** (broken over the stairwell) for any level without a modeled `CCSLAB` — a modeled slab always wins (true edges/cantilevers) — and are **SUNK 200 under wet rooms** (toilet/bath the cut passes through, for floor traps/pipes). Every open terrace stair void gets a **mumty/stair tower** (walls + head slab, exit door on the topmost arriving stair's side). Stored as a live `SectionView`. Reads across **all project files** (floor + component DWGs, Stage 13). |
| `CCPROJECT` | Create/open a **project**: the saved host DWG becomes the coordinator, and a **manifest** (`<host>.ccproj.json` in the project folder, mirrored in the NOD) records floors→files→levels and components→files. Re-running prints the project and refreshes both mirrors. |
| `CCFLOOR` | Add a **floor file bound to a level**: level index (created with CCLEVEL-style defaults if new), floor DWG (created blank if missing — draw its plan around **(0,0)** in that file), and a placement point → the floor is **xref'd into the host** there, the level records its `SourceFile`, and the manifest is updated. |
| `CCXCOMP` | Define a **shared component** (stair-core / lift-core / grid …) as its own DWG: select entities + a base point → WBLOCK'd out (wall-master **opening records carried over**), optionally erase the originals — then **attach it as an xref into the floor files** that use it (at each floor's plan origin). Recorded in the manifest with its `usedBy` levels. |
| `CCSYNC` | Reconcile **manifest ↔ actual xrefs**: reports per floor/component `[OK] [MISSING] [MOVED] [EXTRA] [UNLISTED]`. `Adopt` = manifest ← drawing (record moved inserts, manually added/removed xrefs); `Restore` = drawing ← manifest (re-attach what's missing); `Report` = read-only. |
| `CCWATCH` | Toggle the **project automation** (on by default): switching away from a modified floor/component tab **auto-saves** it; a project file changed on disk **auto-reloads** the host's xref (a changed component reloads the floors using it); stale sections/elevations **auto-regenerate**. `Off` returns to manual save + XREF-Reload. |
| `CCOPEN` | Pick inside a floor's **xref in the host** → its source DWG opens in its own tab, where every CC command works. With `CCWATCH` on, switching back auto-saves + reloads. |
| *(double-click a floor plan)* | **Seamless in-place editing** — a floor xref behaves like a normal drawing: **double-click** anywhere on its plan → it is checked out in place silently (command-line REFEDIT driven with defaults, no dialog; the floor's open tab is saved+closed first since its lock is what breaks raw REFEDIT; the push/reload automation stands down for the session). Edit with normal tools — grips, MOVE, ERASE, STRETCH — **and UNDO works inside the session**. **ESC** (with nothing selected) or **double-click on empty space** → the session **saves back into the floor's DWG** (REFCLOSE Save, confirm alert auto-OK'd), the watcher reloads the xref and rebuilds stale sections. `CCXEDIT` / `CCDONE` are the command-line equivalents (`CCEDIT` is the opening editor). For plain geometry; CC commands are refused mid-session (they route into the floor file by themselves — see below). `XDBLCLKEDIT` is held at 0 while the plugin is loaded so AutoCAD's Reference Edit dialog never competes. |
| *(xref-aware commands)* | `CCWALL` / `CCDOOR` / `CCWINDOW` / `CCROOM` / `CCAREA` / `CCROOMTYPE` / `CCFURNISH` issued **in the host** with picks over a floor's xref are **routed into the floor file**: picks translate to file coordinates, records + heal + furnishing solve happen against that file's database (the open tab's live db, or side-loaded), the file saves itself, and the watcher reloads the xref — the edit appears in the host without leaving it (CCFURNISH even ghost-previews at the xref position while solving in file coords). Moving/erasing *existing* floor geometry from the host goes through `CCEDIT`/`CCDONE` (or open the tab with `CCOPEN`). The automation stands down while a reference edit session holds the xref lock. |
| `CCPUSH` | **Push-down**: any Glenley geometry drawn in the host **on top of a floor's xref** (walls, openings, rooms, tile, fixtures, stairs, beams/slabs) is migrated **into that floor's file** — translated to file coordinates, its opening/stair/room/component records carried into the file's dictionaries, healed there, file saved, host copies erased; the xref reload shows it unchanged. Runs **automatically** after host commands while `CCWATCH` is on. Caveat: host-side UNDO after a push restores the host copies but can't un-save the floor file — re-pushing would duplicate; edit forward instead. |
| `CCFURNISH` | **Auto-furnish a room.** Pick inside a room → (confirm/assign type) → the solver places the template's furniture so everything fits **inside** and nothing overlaps walls / columns / stairs / door-swings / other furniture; counters run along walls and kitchen/bath get a **floor tile hatch** (scale 100, ~70% transparent, islanded around every fixture so the grid never draws over the WC/basin/shower); TV/mirror are **wall-mounted**. Shows a faded **ghost preview** — `Next` cycles alternate arrangements, `Accept` commits, `Cancel`/Esc draws nothing — and reports anything that didn't fit. |
| *(rooms auto-update)* | When a bounding wall moves, each room **re-traces its boundary** and the area/tag update (via the heal cycle). |
| *(CCSWAP / double-click a component)* | Property editor with a **live plan preview** of the selected variant — switch between catalog variants (**learned preset ↔ procedural**) and edit **rotation** + **size %**; regenerated in place. |
| `CCAGENT` | Open the **Glenley AI chat palette** (WebView2, monochrome): streamed Claude chat with per-message **token/cache badges**, a **provider toggle** (Claude subscription ↔ billed API key) and a live **drawing summary** as context. Since **Stage 17 it ACTS**: the model calls the registered CC command tools (walls, columns, sections, elevations, doors/windows, rooms, furnish, stairs, beams/slabs, hatch, dims/tags) in a multi-round **agentic loop** — dry-run first, confirm, execute, **self-verify** — with every tool call shown as a ✓/✗ chip in the transcript. |
| `CCADMIN` | **Gateway mode only.** Sign in to the gateway's admin dashboard (`/admin`) from your browser — bridges the palette's own Google session across (no token to paste), opens the dashboard already signed in. 403s if your account isn't in the gateway's `ADMIN_EMAILS`. |
| `CCUPDATE` | **Self-serve update** (gateway mode, bundle installs): check the gateway's update feed, download + sha256-verify the newest published bundle and swap it into the installed `GlenleyCore.bundle` — AutoCAD keeps running the old build (locked DLLs rename aside as `*.ccold`), the new version loads at the next start. The palette does the same on its own: it checks once when opened and shows an **UPDATE — INSTALL** bar when a newer bundle is published (publishing runbook: `server/README.md`). Dev NETLOAD builds are refused (git pull + build instead). |
| `CCINDEX` | Build/refresh the **Building Index** over **all project files** (host + side-loaded floors/components): every CC object → `{handle, file, level, type, layer, room, bbox, params, provenance}` + a short description embedded **locally** for NL retrieval. `Update` (default) rescans only **stale** files (tracker-touched or changed on disk), `Rebuild` scans all, `Status` reports staleness. Persists to `<host>.ccindex.json`. |
| `CCINDEXQ` | Query the index from the command line (the target finder's API): `level=1 type=stair`, `type=door room=kitchen`, `file=L2`, `top=10`, plus free words as a **semantic text query** over the descriptions. |
| `CCFLOORREAD` | **Read a floor through the xref** (Stage 16A): resolve a floor ("ground", `L2`, a level index/name; Enter = the active floor file) → its source DWG is side-loaded and the REAL contents print — walls with centerlines/widths, rooms with areas, doors/windows resolved onto their walls, stairs, columns, structure, fixtures — without opening the file. The chat palette does the same automatically when a message mentions a floor, so the AI sees inside the xref instead of "one block reference". |
| `CCLSP` | Export a floor's **canonical `.lsp` script** (Stage 18) and print its block index — every drawable object as an id-tagged, region-editable entmake block (walls/columns/structs with identity XData; stairs/components exploded to primitives; derived content read-only). The same regions the AI edits via `apply_lsp_edit`. |
| `CCRULES` | Create/open the project's **`.carsonrules`** (Stage 19b) — plain-text conventions (layers, naming, units, default sizes) injected into the AI's system prompt every turn. |
| `CCCHECKPOINT` / `CCRESTORE` | Take / restore an **AI checkpoint** (Stage 19e): floor/component DWGs snapshotted to `.cccheckpoints\` + host entity/view state. The executor checkpoints automatically before each turn's first mutating tool; `CCRESTORE` (or the palette's RESTORE button) reverts the last AI change. |
| `CCPICKPT` / `CCPICKRECT` / `CCPICKSEL` | **Attach drawing coordinates to the chat** (the palette's +POINT / +RECT / +SELECTION buttons): pick a point, drag a rectangle, or grab the current selection (kind + handle + centre per entity) — the text drops into the chat input so the AI acts on exactly what you pointed at. |
| `CCEVAL` | Run the **eval suite** (Stage 20 + the Stage-21 ingest cases): parser/diff/guardrail/classifier cases everywhere, plus exact resolver + ingest-build evals against a synthetic model when the drawing is blank (skipped on real projects). Headless: `eval\run-eval.ps1` (accoreconsole) — exit 0 = green. |
| `CCCALIBRATE` | Set the **ingest scale/units** (Stage 21): pick two points + type the real distance (`3000`, `3.5m`, `12ft`…) or select a **dimension entity** — stores mm-per-source-unit in the drawing for the whole ingest session (`Show` / `Clear` to inspect/reset). Mandatory for images, recommended for unknown-unit DWGs. |
| `CCINGEST` | Show the current **ingest session**: the candidate listing (kind, confidence, size, source back-refs, unclassified count) + refresh the ghost overlay. |
| `CCINGESTREVIEW` | Walk the pending candidates: **Accept / Reject / Fix** (width/thickness, retype role-family-type) **/ All** (bulk accept) **/ Skip / Quit** — the overlay highlights the one under review; a rejected candidate's ghost disappears (nothing was ever drawn). |
| `CCINGESTBUILD` | **Materialize the accepted candidates as CC objects** (checkpoint first): walls via the CC wall model, openings hosted on the nearest wall, rooms through Stage-9, columns, furniture from the Type Catalog — then Stage-3 heal + a **verify pass** that re-reads everything it claims to have built. Source geometry is never deleted. |
| `CCINGESTCANCEL` | Discard the ingest session — nothing was built, the source is untouched. |
| `CCINGESTTEST` | Draw a small **plain sample plan** (double-line walls, column square, door swing, room label, sofa block, stray squiggle — zero Glenley objects) and classify it into a session: the Stage-21 acceptance loop before the real readers (Stages 22–24) exist. |
| `CCTRACE` / `CCFROMSINGLELINE` | **Single-line plan → CC** (Stage 22): select the centerline entities (or pick a layer — dims/labels/symbols around the plan are swept in automatically), choose default exterior/interior thicknesses → the network is graphed (split at junctions, door **gaps bridged into one continuous wall**), enclosed loops become rooms **named from the labels inside them**, gaps become door/window candidates (a matching swing arc or window block confirms the type), and every linear dimension is **verified against the drawn segments** — all shown in the dry-run listing/ghosts BEFORE anything is built. Then `CCINGESTREVIEW` → `CCINGESTBUILD` as usual. Thickness-range dimensions (50–600 mm) near a wall set that wall's width. |
| `CCTRACETEST` | Draw the built-in **single-line 2BHK sample** (13 centerlines with 3 arced + 1 bare door gap, 4 true dimensions, 5 room labels) and trace it — the Stage-22 acceptance loop. |
| `CCFROMIMAGE` | **Raster plan → CC via AI vision** (Stage 23): pick a photo/scan (png/jpg/webp/gif) → attached as an underlay → **mandatory calibration** (two picked points + a real distance, or the **median of the printed dimensions and written room sizes** — feet-and-inches parsed by the tool) rescales the underlay to true millimetres → the vision LLM vectorizes walls/**room boxes + written sizes**/openings/columns/labels/dimensions in pixels → **wall runs the trace missed are drafted from the room boxes** (deduped against the traced walls, door holes kept open, review-flagged), the **printed dimensions and written room sizes reshape the wobbly geometry onto a rectilinear grid** and doors are oriented to open into the room, structured by the Stage-22 network rule — ghosts overlay the image so the fit is visible, then the usual review → build. Nothing is built until you accept. |
| `CCIMAGETEST` | Run the identical image pipeline on a **canned vision response** — `Simple` (two-room plan, thickness read off the image, an AI door confirming a bridged gap, one true printed dimension), `Rectify` (a deliberately **skewed** room whose printed 6000×4000 dimensions square it to a true rectangle) or `Rooms` (an **under-traced** plan whose room boxes draft the missing wall and whose written sizes set the spans) — no API key, no photo. |
| `CCADOPT` | **Adopt a non-Glenley DWG as CC objects** (Stage 24): scan the active drawing (`All`/`Selection`) or a side-loaded `File` — double-line walls recover from parallel-line pairs at their **measured** widths, single lines via the Stage-22 path, columns/swings/blocks/labels via the shared classifier; collinear runs **merge into one wall** through junctions and across door gaps, EXT/INT comes from **loop adjacency**, enclosed loops become named rooms, dimensions verify the recovered geometry, source layers map to standards. Already-built objects are skipped — **re-running is idempotent**. Review/build via `CCINGESTREVIEW` / `CCINGESTBUILD`; unknown geometry is flagged, never dropped. |
| `CCADOPTTEST` | Draw the built-in **vanilla 2BHK** (every wall as two plain face lines, swings, labels, true dims, a column square, a `MYSTERY-01` block) and adopt it — the Stage-24 acceptance loop. |
| `CCCIRC` / `CCCIRCTEST` | **Circulation & connectivity analysis** (Stage 26): `CCCIRC` builds the deterministic room/door graph for every floor (entrance, rooms, corridors, stair as nodes; doors as edges, probed through the real wall faces) and prints the report — per-room **reachability from the entrance**, the **narrowest width** along each best route (widest-bottleneck routing), **room-through-room** detection (en-suite excepted), **dead-end corridors**, corridor/door widths vs the **KB minimums**, stair reachability per floor + the multi-storey **vertical-link** summary — every violation citing its KB rule id; failing rooms/doors ghost-highlight transiently. The AI calls the same engine as the read-only `analyze_circulation` tool. `CCCIRCTEST` runs the built-in sample plans (healthy 2BHK, blocked room, through-room, 800 mm corridor, dead end) through the engine — no drawing needed. |
| `CCDETECTROOMS` | **Rooms from the wall graph** (field fix): walks the CC wall centerlines (the Stage-22 planar-face machinery — view-independent, exact, headless-safe), finds every enclosed loop ≥ 1.5 m² with no room yet and creates it as a room record + boundary + area tag + its boundary doors; **corridor-shaped loops are typed `corridor`** (a stated default), and smaller enclosed pockets (a 1.1 m² WC) are **reported by size and centre with the `create_room` fix** instead of skipped silently. Idempotent — re-running fills only new loops. The AI's `detect_rooms` tool is the same engine (with floor routing); it is the step that turns a freshly drawn wall layout into rooms the circulation/adjacency analyses and furnishing can read. |
| `CCDESIGNCHECK` / `CCPLACETEST` | **Placement scoring + adjacency + clearances** (Stage 27): `CCDESIGNCHECK` runs the **adjacency check** (the KB's desired-adjacency matrix per building type vs the plan's real door/wall topology — "toilet opens into the kitchen" [ADJ-02], "kitchen not near dining" [ADJ-01]) and the **clearance/offset checks** (door swings that cannot open 90° on any hinge [CLR-02], sliver wall offsets [CLR-04], plot **setbacks** when a SITE/BOUNDARY polyline exists [CLR-01], furniture gaps from real catalog footprints [CLR-03]) over every floor, with measured mm values; failures ghost-highlight. The AI drives the same engines via the read-only `check_adjacency` / `check_clearances` / `score_placement` tools — the last one **scores candidate locations** (stair/room/column…) per aspect (reachability, centrality, fit, not-blocking-openings, grid alignment, vertical stacking) and can **auto-generate ranked candidates** from the plan's public rooms; analysis only, nothing placed. `CCPLACETEST` runs the built-in sample plans through all three engines — no drawing needed. |
| `CCPROPOSE` / `CCPROPOSEPICK` / `CCPROPOSECLEAR` | **Advisory propose-and-place** (Stage 28): `CCPROPOSE` ghosts ranked stair placements (footprint rectangles + centre stars, transient) and prints the **advisory brief** — recommendation with the per-aspect why (rules cited, values measured), pros/cons, alternatives; **nothing is built**. `CCPROPOSEPICK` places one option after an explicit Yes (checkpointed); `CCPROPOSECLEAR` discards. In chat the brain uses the same session via `propose_placements` (ghosts + brief) and the **confirm-gated** `place_proposal` — which refuses without a session, without the user's pick, or without `confirm=true`, and places the pick at the proposal's exact stored coordinates through the deterministic stair/column engine. |
| `CCLAYOUTTEST` / `CCCRITIQUE` | **Generative residential layout + plan critique** (Stages 29-30): `CCLAYOUTTEST` solves the built-in 2BHK brief through the deterministic layout engine — program synthesis (authored standards table: target areas, minima, zones, plumbing) → zoned plan (living+balcony fronting, dining hub distributing through a **compact corridor stub** (~4%, never a full-width band), master/outer bedroom at full depth, one back-to-back wet toilet column, corner-hinged doors, windows) → **furnished** (beds/wardrobes/sofa/dining set/kitchen run/WC fixtures + a foyer shoe-rack/showcase at the entrance) — and **stages it all as ghost candidates** in the standard ingest session (review with `CCINGESTREVIEW`, build with `CCINGESTBUILD`; nothing is built unreviewed). The palette drives the same engine via `generate_layout` for any "design a house / N-BHK" brief. `CCCRITIQUE` scores the plan as built (PASS/WARN/FAIL): **grid-itis** (different programs at near-identical sizes), stretched proportions, habitable rooms without daylight [ROOM-02], scattered plumbing [ADJ-04], bedrooms straight off the living [ADJ-03], **circulation share** (corridor % of floor), plus the full circulation/adjacency/clearance roll-up — every finding measured and carrying its fixing call; the AI twin is `critique_plan`. |
| `CCLAYERSYNC` | **Re-apply the standard layer palette** (Stage 31) to every standard layer that already exists in the drawing (colors + linetypes; lock states untouched). `EnsureLayer` itself never recolors — this is the explicit upgrade path for drawings created before a palette change. |
| *(palette brain icon)* / `CCBRAINKB` | **Architect Brain** (Stage 25): the brain icon in the chat palette toggles architect mode on/off (per session, off by default). On → the architect persona wraps the executor prompt and the **rules KB** loads: design questions ("is this stair wide enough?", "can the toilet open into the kitchen?") get **advisory, plan-grounded answers where every judgement cites its rule id + the measured value** (`stair width 1000 >= min 900 [STAIR-01]`). Off → plain executor/finder. `CCBRAINKB` creates/opens the editable KB override (`%LocalAppData%\CarsonCore\architect-rules.json`, seeded from the built-in rules) — **add or re-tune rules with no recompile**; a broken file falls back to the built-ins with a visible note. |
| `CCFIND` / `CCFINDCLEAR` | **Target finder dry-run** (Stage 16B): a natural-language request → a `ResolvedIntent` with REAL counts + locations, **no changes made**. "add a column at every junction and corner of the ground floor" → loads `2bhk-L0.dwg`, runs the **wall-graph analysis** (corners / T-junctions / X-crossings / endpoints from the same centerline masters the healer unions) and reports "6 corners + 4 T-junctions = 10 candidate points", each carried in `targetPoints`, highlighted with **transient** markers (never in the DWG — `CCFINDCLEAR` erases). Rooms ("the kitchen on L1") and named objects resolve too; a singular "the staircase" matching several **asks which** (ranked active-floor first); a nonexistent target reports not-found. Prints the intent JSON (files, handles, points, proposed tool-call/lisp path, confidence) — the exact contract the executor stage consumes. The chat palette runs the same resolver on action-like messages and presents the dry-run. |

## Doors & windows (procedural types + swap)

All apertures are **procedural** (no imported blocks). A type implements `IObjectType` (`Family`,
`Key`, `Display`, `Draw`) and is registered into `TypeCatalog`; this is the seam a future
imported-block backend plugs into (Stage 8) with no change to swap logic. Doors: single-swing,
double-swing, sliding, pocket, opening. Windows: fixed, sliding, casement, double-casement, bay,
pocket, opening.

An opening is stored in a named-object dictionary (`CARSON_OPENINGS`) as *family + type + host
wall id + distance-along-the-centerline + width + hand* — no geometry of its own. Healing places it
from its host (so it **follows the wall** when the wall moves), **subtracts its footprint** from the
wall region (the break), and redraws the chosen type's symbol (tagged so a pick resolves back to the
record). Every repair-aware edit just mutates the record and re-heals, which keeps wall + symbol
consistent.

## Components & preset blocks (Stage 8)

The furniture / fixture library the furnishing engine (Stage 11) draws from. Every component — a
procedural symbol *or* a learned preset block — is an `IComponentType : IObjectType` in the **same
Type Catalog** as doors/windows, registered under its generic **role** as its `Family` (`wc`,
`bed-double`, `sofa`, `car`…). So a role's procedural symbol and any preset blocks form one
**swap group**, and `CCSWAP` / double-click switches between them with no new plumbing.

- **Procedural components** (`ComponentCatalog`) — bed (single/double/king), sofa, coffee/dining/
  conference table, chair, wardrobe, desk, WC, washbasin, shower, bathtub, kitchen base/overhead,
  sink, hob, fridge, TV, car (parking stall), solar panel. Each declares a real-world
  **footprint** (for collision) and a **placement hint** (`AgainstWall` / `Corner` / `Centered` /
  `WallMounted` / `GridUnit` / `Free`) for the arrangement engine, and draws its plan symbol in a
  local frame inside an anonymous block placed with rotation.
- **Learned-preset backend** (`PresetBackend`) — `PresetBlockType` draws by inserting an imported
  DWG/DXF block; the importer **measures the block's extents** so it has a footprint like any
  component. Presets persist in a `CARSON_PRESETS` dictionary and re-register on reopening.
- **Preset-preference routing** (`PresetRouting`) — maps a generic role (with synonyms, e.g.
  `toilet`→`wc`, `couch`→`sofa`) to the best catalog entry: a **learned preset first**, the
  procedural component as fallback. Furnishing resolves every template component through this.
- **Auto-router** (`PresetAutoRouter`) — classifies a whole block library **by name** so the user
  hands over a 100-block DWG/DXF and the plugin decides where each block goes, skipping the views it
  draws itself (elevations / doors / stairs). `CCLIBIMPORT` batch-imports + measures + registers;
  `CCLIBREPORT` previews the routing without importing.

A placed component is stored geometry-free in `CARSON_COMPONENTS` (role, type key, position,
rotation, scale, layer) and regenerated from the catalog — so a swap redraws it in place. The
property editor shows a **live plan preview**: one symbol definition renders to both AutoCAD and
the GDI+ preview via an abstract pen (`ComponentPen` → `AcadPen` / `PreviewPen`), and a learned
preset previews from its own block geometry (curves sampled).

## Rooms (Stage 9)

A **Room** is a first-class object: the closed boundary of the wall network around a picked point,
with a name, a type (stub taxonomy — full set in Stage 10), and the openings on its boundary. It is
the container the furnishing engine (Stage 11) will fill.

- `CCROOM` traces the loop with the same boundary tracer `CCHATCH` uses (smallest closed loop around
  the seed), draws the boundary polyline on `A-AREA`, and stores the room geometry-free in
  `CARSON_ROOMS` (id, name, type, **seed point**, boundary points, boundary openings).
- `CCAREA` computes the polygon area (shoelace) and places a name/type + `m²` label on `A-ANNO`.
- **Reactive:** the heal cycle re-traces every room from its stored seed and redraws the boundary +
  tag, so moving a bounding wall updates the room — boundary, area and boundary-door list all follow.

### Taxonomy + furnishing templates (Stage 10)

`RoomTaxonomy` is the building-type → room-type registry plus the shared common-spaces set
(residential / hotel / hospital / office / gym / retail / education / parking, + toilet, kitchen,
conference, waiting, ICU, parking-lot, solar-grid…). Adding a type = adding a registry entry.

`FurnishingTemplates` holds a **per-room-type recipe** as pure data: an ordered list of
(Stage-8 component role + `PlacementRule` from the §3 vocabulary — AgainstWall / Corner / Centered /
WallMounted / CounterRun / GridUnit / Perimeter / Free — + priority, count, clearance, face-into,
tile-hatch), under one of two strategies (**template arrangement** or **grid/array**). Authored:
toilet, kitchen, bedroom, master-bed, living, dining, conference, ICU, waiting, workstations,
parking-lot, solar-grid. Every role is validated against the catalog.

### Furnishing engine (Stage 11)

`CCFURNISH` fills a room deterministically. `FurnishingSolver` is **pure** (its own `Vec2`/`Geo2`
geometry — no AutoCAD, so the collision/containment math is unit-tested standalone): given the room
boundary, the template's resolved components (each via the preset-preference map → measured
footprint), and the obstacles (columns, stairs, other furniture, door-swing zones), it places
high-priority items first so that **every footprint is contained** in the boundary and **nothing
overlaps** an obstacle or another item (SAT), honouring AgainstWall / Corner / Centered /
WallMounted / CounterRun / GridUnit / Perimeter snapping + clearances. Whatever can't fit is
returned as **skipped** (never overlapped); `Next` cycles deterministic alternate arrangements. The
command gathers obstacles, previews the result as faded **transient ghost** geometry, and on Accept
commits real components (reusing the Stage-8 builder) + a floor **tile hatch** for wet rooms.

## Building / Levels model (Stage 12A)

The multi-floor foundation for sections/elevations. A **Building** is an ordered list of **Levels**
`{ index, name, FFL, floor-to-floor height, slab thickness, planOrigin }`, persisted in
`CARSON_BUILDING` (survives save/reload). Floor plans are drawn **separately**; each level records
where its plan sits (`planOrigin`), so a single cut line drawn in one reference plan can be mapped
into every level's plan and stacked by FFL into one combined section (Stage 12C).

`BuildingModel` provides the transforms: `PlanToFootprint` / `FootprintToPlan` (shared building
footprint), `PlanToBuilding` (footprint XY at the level's real Z), and `MapCutToLevel` (propagate a
point from the reference plan into any level's plan). Distinct floors point to different plans;
several levels may share one plan (typical-floor instancing) by reusing a `planOrigin`.

### Structural objects (Stage 12B)

Beams, slabs, plinth and parapet are plan entities that carry their **Z data** in `CARSON_WALL`
XData (`marker + level index + width/depth or thickness`), so the section generator (12C) derives
their real elevation from the Building model and the section reactor (12E) can watch them. `CCBEAM`
draws a path (dashed edge lines on `S-BEAM`, depth → "beam bottom" = FFL + height − depth); `CCSLAB`
a thickness'd boundary on `S-SLAB`; `CCPLINTH`/`CCPARAPET` slab-like bands on `S-FNDN`/`S-PARAPET`.
They don't affect wall junctions, so the wall reactor ignores them.

### Section generator (Stage 12C)

`CCSECTION` turns **one cut line** into a **combined full-height section**. For each level,
`SectionGenerator` maps the cut into that level's plan (`MapCutToLevel`), collects the crossed
objects (walls, columns, beams, openings, stair — and plinth/parapet), projects them to real Z via
the §2 height model, and stacks them by FFL. Section coordinates are `(X = distance along the cut,
Y = real elevation)`, placed at the chosen point: walls/columns **poché** (FFL → slab soffit), beams
**solid-black** under the slab, **slab/roof bands** at each FFL, the **stair stepped** between FFLs
(with landing), **doors/windows** as elevation rectangles at sill→head, and a **ground line + earth
hatch + foundation/parapet**. The result is a `SectionView` (cut in reference-plan coords + level set
+ placement + content hash) persisted in `CARSON_SECTIONS`, ready for live regeneration (12E). All
emitted geometry is tagged `SECTION` so a rebuild erases + redraws.

## Project model & xref split (Stage 13)

A building can be organised as **multiple DWGs linked by xref**: a **HOST/coordinator** DWG (levels
model, manifest, sections), **one DWG per floor**, and **shared component** DWGs (stair-core,
lift-core, grid) xref'd into the floors that use them. The **manifest** describes the whole project:

```json
{
  "project": "villa",
  "host": "villa.dwg",
  "floors": [
    { "level": 0, "name": "Ground", "file": "villa-L0.dwg", "ffl": 0, "height": 3000, "insert": [0, 0] },
    { "level": 1, "name": "Level 1", "file": "villa-L1.dwg", "ffl": 3000, "height": 3000, "insert": [30000, 0] }
  ],
  "components": [
    { "name": "stair-core", "file": "villa-stair-core.dwg", "usedBy": [0, 1, 2] }
  ]
}
```

It lives as `<host>.ccproj.json` **in the project folder** and is **mirrored into the host's NOD**
(`CARSON_PROJECT`), so either survives losing the other; `CCSYNC` reconciles both against the xrefs
actually attached.

**File-aware levels (generalised 12A).** A `Level` now maps to a **file + origin**: `SourceFile`
names the DWG its plan lives in ("" = the host itself) and `PlanOrigin` is in *that file's*
coordinates (conventionally `(0,0)`). `ProjectModel.EffectiveLevels` re-bases every file-bound level
to **where its xref sits in the host**, so the host display becomes the one shared coordinate space
— origins, cut mapping and all Stage-12 footprint math work unchanged whether the building is one
file or many.

**Multi-file sections/elevations.** `SectionGenerator` collects through
`ProjectModel.ForEachSource`: the host database first, then each floor DWG **side-loaded**
(`ReadDwgFile`, never opened in the editor), then the component DWGs xref'd into each floor — every
object shifted by its file's xref insertion (floor + nested component insert). Walls, columns,
beams/slabs, openings, stairs, rooms and the plan grid are all read this way, so one cut line in
the host sections geometry from **every** file. The section content hash also folds in the floor /
component files' **write times**, so saving a floor file marks dependent sections stale.

**Automation (`ProjectWatcher`, toggled by `CCWATCH`).** The host reads the floor **files on
disk**, so the whole edit loop is automated: switching away from a modified floor/component tab
**auto-saves** it; a `FileSystemWatcher` on the project folder (plus a check on host activation)
detects changed files and **auto-reloads** the matching xrefs (a changed component reloads the
floor xrefs that use it — nested refs re-resolve with their parent); the 12E reactor then rebuilds
the sections whose content hash went stale. Both reactors also **flush their queued work before any
SAVE**, so a drawing no longer re-flags itself modified a second after `QSAVE` (previously the
coalesced idle heal landed just behind the save).

> With `CCWATCH Off`: save floor files manually and `XREF → Reload` in the host before
> regenerating sections.

### Stage-13 test steps

1. Build, restart AutoCAD, `NETLOAD load\CarsonCore.dll`.
2. New drawing, **save as** `villa.dwg` in an empty folder → `CCPROJECT` → Enter — creates
   `villa.ccproj.json` + the NOD mirror.
3. `CCFLOOR` three times: levels **0, 1, 2** (defaults: Ground/L1/L2, FFL stacking, h 3000), files
   `villa-L0/1/2.dwg` (created blank), each placed at its own clear spot → three xrefs appear.
4. Open each `villa-Ln.dwg`, draw its plan **around (0,0)** (`CCWALL` shell + partitions, `CCDOOR`/
   `CCWINDOW`, `CCSLAB`/`CCBEAM` as usual), save. In the host: `XREF → Reload All`.
5. In the host, draw the stair-core (walls + `CCSTAIR`) anywhere clear → `CCXCOMP`, name
   `stair-core`, select its entities, base point = the corner that must land on each floor's (0,0)
   → attach into `0,1,2`. Reload xrefs — every floor now carries the shared core; the manifest
   lists the component with `usedBy: [0, 1, 2]`.
6. `CCBUILDINGINFO` — each level shows `file villa-Ln.dwg`; open `villa.ccproj.json` — floors →
   files → levels + components all listed.
7. `CCSECTION` across the ground-floor xref → the combined 3-storey section reads walls/openings/
   stairs from **every floor file** and the shared component.
8. `CCSYNC` → all `[OK]`. Then detach a floor xref (or attach a stray DWG / open a floor file and
   erase its component xref, save) → `CCSYNC` reports `[MISSING]`/`[EXTRA]`; `Adopt` records
   reality into the manifest, `Restore` re-attaches what the manifest expects.

## AI shell — chat palette (Stage 14)

The first slice of the AI controller (`ai-controller.md` §1/§9): **`CCAGENT`** opens a WebView2
chat palette (monochrome, docked right) wired to Claude. (Stage 14 was chat-only; the Stage-17
executor below gave it tools.) The palette is a **fixed-scale UI**: user zoom (Ctrl+wheel/pinch)
is disabled and the default scale is 80%; it **chimes** when a turn finishes and — with a
different sound — when a question or an Apply/Reject decision is waiting, and `ask_user`
questions render as **clickable option buttons**.

- **Provider toggle** (`SUB`/`API` button, or env `CARSON_LLM_PROVIDER`, or
  `HKCU\Software\CarsonCore\LlmProvider`): *subscription* (default) authenticates with the Claude
  Code login (`%USERPROFILE%\.claude\.credentials.json`, Bearer + OAuth beta, auto-refreshes the
  expired access token via the stored refresh token); *api* uses the billed `ANTHROPIC_API_KEY`
  (env or `HKCU\Software\CarsonCore\ApiKey`).
- **Model:** latest Sonnet by default; override via `CARSON_LLM_MODEL` env or the `LlmModel`
  registry value.
- **Prompt caching:** the static system prompt and the conversation tail carry ephemeral
  breakpoints, so each turn re-reads the whole prior context at ~10% price; the per-turn **drawing
  summary** rides *after* the system breakpoint so drawing changes never bust the cache. Each
  reply shows badges: `cache hit/write/miss`, input (with cached count), output, ₹cost; the footer
  tracks session cost + context %.
- **Drawing context:** every message includes a live read-only summary of the active drawing —
  project floors/components (manifest), levels, Glenley object counts by marker, entity counts by
  type/layer — so "what's in this drawing?" answers factually.
- **Manual toolbox** (field UX): a vertical icon rail on the palette's **left edge** launches the
  interactive drafting commands with one click — the manual twin of the AI tools, for when drawing
  it yourself is faster than describing it. Grouped **DRAW** (wall, door, window, column, stair,
  grid), **VIEWS** (cut section, elevation, update views), **ROOMS** (detect, define, furnish,
  hatch), **ANNOTATE** (dim, tag, schedule) and **SAFETY** (heal walls, checkpoint, restore); the
  chevron at the top slides the rail open to show labels, tooltips teach each command's prompts,
  and every launch is logged in the LOG panel. The rail greys out while an AI turn is running (a
  manual edit mid-turn would invalidate the executor's verification), and the C# bridge only
  accepts commands from a fixed allowlist — the page can never run an arbitrary string.

Test: `NETLOAD` → `CCAGENT` → palette opens (command line prints provider + model) → ask
*"what's in this drawing?"* → streamed reply describing floors/levels/counts; second message shows
`cache hit` on its badge; the `SUB`/`API` button flips the provider (status line updates).

Files: `src/CarsonCore/Ai/` — `LlmAuth.cs` (provider/auth/refresh), `LlmClient.cs` (streamed
`/v1/messages` + caching + usage), `AgentPalette.cs` (PaletteSet + WebView2 bridge), `chat.html`
(embedded UI), `DrawingSummary.cs`, `MainThread.cs` (background→UI-thread marshal),
`AgentCommands.cs` (CCAGENT).

## Backend gateway (ship path, dev deployment)

The shippable architecture: the plugin makes **no direct Anthropic calls and holds no Anthropic
credentials**. Setting `CARSON_GATEWAY_URL` (env, or `HKCU\Software\CarsonCore\GatewayUrl`)
switches `LlmClient` to POST every turn to the **Glenley Gateway** (`server/` — ASP.NET Core in
Docker, one `docker compose up -d --build` on EC2), authenticated by **Google Sign-In**
(`Ai/GoogleAuth.cs`: browser consent → loopback redirect → PKCE; the palette header grows a
**SIGN IN / account** chip). The gateway verifies the id_token's signature/issuer/audience —
**chat itself has no email allowlist**, by design (see `server/README.md`) — attaches the
upstream credentials it alone holds (dev: the Claude Code subscription login on the EC2 box,
auto-refreshed; launch: `CARSON_UPSTREAM=api` + `ANTHROPIC_API_KEY`), relays the SSE stream back
**byte-for-byte** (client streaming/caching/badges unchanged), and **logs every request** —
SQLite summary rows (who/when/model/tokens/duration/outcome) plus full per-day JSONL bodies for
exact replay. Unset `CARSON_GATEWAY_URL` and the old direct dev connection (SUB/API) still works.
Setup runbook: `server/README.md`.

**Admin dashboard** (`GET /admin`, gated separately by `ADMIN_EMAILS`): every user's request
history in one page — summary cards, per-user rollup, filterable recent-requests table. Sign-in
is one AutoCAD command, `CCADMIN` — it bridges the palette's own Google session into the browser
(mints a one-time code, opens the browser already signed in) rather than a copy-pasted token,
since the plugin's OAuth client is Desktop-app type and can't run a normal browser "Sign in with
Google" button. `AdminAuth.cs` / `AdminSession.cs` / `AdminPage.cs`, command in `AgentCommands.cs`.

Test: deploy per `server/README.md`, `curl /health` → `upstream_readiness: ready`; set the three
env vars on a dev machine, restart AutoCAD → `CCAGENT` header shows `gateway · <model>` and SIGN
IN; sign in (browser round-trip lands back in the palette as a note) → ask anything → streamed
answer. `CCADMIN` → browser opens to `/admin` already signed in (if the account is in
`ADMIN_EMAILS`) showing that turn's row in the requests table.

## Installing / publishing the plugin (autoloader bundle)

Users get the plugin as an AutoCAD **autoloader bundle** — no NETLOAD, no scripts in the
drawing: AutoCAD scans `%APPDATA%\Autodesk\ApplicationPlugins\*.bundle` at startup and loads
`GlenleyCore.bundle` (a `PackageContents.xml` manifest + the DLL closure) automatically, palette
and all. Tooling in `deploy/`:

- `deploy\make-bundle.ps1` — Release build → `deploy\out\GlenleyCore.bundle` +
  `GlenleyCore-<version>.zip` (version stamped from the csproj; this zip is the publishable
  artifact, attached to a GitHub Release per version).
- `deploy\Core.ps1` — installs the bundle for the current user (builds it first when run
  from a clone; also accepts an extracted release zip), sets the three gateway env vars
  (`-SkipEnv` to leave them), and checks for the WebView2 runtime. `deploy\UninstallCore.ps1`
  removes it. `install.cmd`/`uninstall.cmd` are the double-click launchers for these (Windows
  opens a bare `.ps1` in Notepad instead of running it).
- **Never NETLOAD `load\CarsonCore.dll` on a machine with the bundle installed** — the double
  load makes every command name a duplicate, and duplicate registration aborts silently.
  Dev boxes use NETLOAD, tester/user boxes use the bundle: pick one per machine.

Test: `deploy\make-bundle.ps1` → zip appears with the csproj version; `deploy\Core.ps1` (with
AutoCAD closed) → start AutoCAD 2024 → `CCPING` answers without any NETLOAD → `CCAGENT` opens
the palette → SIGN IN → a turn streams through the gateway.

## Building index (Stage 15)

Cursor's "codebase index" for the building (`ai-controller.md` §3) — the substrate the target
finder (next stage) resolves against.

- **Scanner** (`CCINDEX`): walks the host + every manifest floor/component DWG (side-loaded,
  read-only, one entry per displayed xref instance in **host coordinates**) and reads each CC
  object into an `IndexRecord`: handle, file, level (stored index for structs, nearest plan
  origin otherwise), type + subtype (wall role / opening type / component family), layer,
  containing room, bbox, compact params, and reserved `lspBlockId`/`lineRange` provenance fields.
  Walls/columns/structs come from XData; openings/rooms/stairs/components/section-views from
  their NOD records (entity handles matched back via markers).
- **Semantic layer:** every record gets a short deterministic description ("exterior wall 230mm
  thick, 4.2m long, level 1 (Level 1), file 2bhk-L1.dwg, in room Kitchen") embedded with a
  **local feature-hash vector** (FNV-1a bag-of-words, 128-dim, L2-normalized — deterministic, no
  network; it's retrieval, not design). `IndexFilter.Text` ranks by cosine.
- **Freshness:** `IndexTracker` hooks every open document's `ObjectAppended/Modified/Erased` and
  marks the touched file + handle dirty (Glenley-marked entities only); edits that bypass open
  documents (routed commands, auto-push, REFCLOSE) are caught by **file write-time stamps**
  recorded at scan. `CCINDEX` Update rescans exactly the stale files and keeps the rest.
- **Persistence:** `<host>.ccindex.json` in the project folder — reloaded lazily on first use
  after reopen (`CCINDEX Status` shows what went stale while closed).
- **Query API:** `BuildingIndex.Query(db, new IndexFilter { Level=4, Type="stair", Room=…,
  Text=… })` — `CCINDEXQ` is its command-line face.

Test: open the project host → `CCINDEX` Rebuild → per-type counts print. `CCINDEXQ` →
`level=1 type=stair` → exactly the level-1 stair(s). Move a wall (or CCFURNISH a room) →
`CCINDEX Status` shows the file stale with N object(s) touched → `CCINDEX` Update rescans just
that file. Close + reopen AutoCAD → `CCINDEXQ` still answers (persisted index), `CCINDEX Status`
reports any files edited while closed.

## Executor brain — tool-call path (Stage 17)

The **action layer** (`ai-controller.md` §5 TOOL-CALL, §7): a confirmed ResolvedIntent — or a
direct, unambiguous command — is now **executed** through CC command tools, then verified.

- **Tool Registry** (`Ai/ToolRegistry.cs`): the CC commands exposed as typed LLM tools —
  `draw_wall`, `create_column_layout`, `draw_grid`, `draw_section`, `draw_elevation`, `add_door`/
  `add_window`/`swap_opening`/`delete_opening`, `create_room`, `tag_room_areas`, `furnish_room`,
  `draw_stair`, `draw_beam`/`draw_slab`, `hatch_area`, `place_component`, `copy_objects`,
  `add_dimension`/`add_tag`,
  `update_views`, plus read-only `read_drawing` and `resolve_target`. Every tool **wraps the same
  deterministic engine its interactive command runs** (no new geometry logic), takes host-mm
  coordinates, and **routes edits into floor files** through the xref hit-test exactly like the
  commands do (Stage 13).
- **Stair default placement** (field rule): `draw_stair` with **no corners** places the stair
  itself — always the standard **U (dog-leg)**, its first flight **along an EXTERIOR wall**
  (longest run first, body opening into the plan), full site validation before building, and the
  reply says where. The model never invents stair coordinates; with no location it omits corners.
- **Interaction & session tools**: `ask_user` renders a question with **clickable option
  buttons** in the chat (like a form — the click arrives as the user's next message; the palette
  also **chimes** when a turn finishes or a question/Apply decision is waiting); `create_drawing`
  makes the work **folder + a fresh .dwg** and switches to it (never overwrites); `switch_drawing`
  activates an open **tab** by name fragment or opens an existing .dwg path. The file/tab tools
  are interactive-only (headless-gated) and fail closed with the open-tab list. `export_sheets`
  publishes the plot-ready **sheet set** (see the sheet-set section below) into a new dwg and
  opens it in a background tab — the active drawing never changes.
- **Agentic loop** (`Ai/Executor.cs`): a palette turn streams the reply; `tool_use` blocks execute
  on the AutoCAD main thread, results return as `tool_result` blocks, and the model continues —
  multi-step — until it stops calling tools (bounded rounds; the last round is tool-less so the
  turn always ends in text).
- **Crash containment** (old repo's `SafeExecuteTool`): a throwing tool becomes an `error: …`
  result the loop recovers from — one buggy call never kills the chat turn.
- **Self-verify gate** (old repo's self-test): after a mutating round the drawing is re-counted
  (host entities + per-floor CC objects + stored views); *"nothing changed"* is handed back as a
  problem to diagnose (bounded retries), and the real post-state grounds the model's report.
- **Guardrails:** only registered tools exist (no free-draw, no raw entities); while the 16B
  resolver's intent carries a **clarifying question**, mutating tools are **blocked** (ask first,
  execute next turn); an intent whose path is **lisp-editorial** runs the turn with tools disabled
  and is handed off to Stage 18 — never force-drawn.
- **Tools are prompt-cached** (a breakpoint on the last definition), so the per-round overhead of
  the registry is a cache read.

Test: `CCAGENT` → *"add a column at every junction and corner of the ground floor"* → dry-run
counts + highlights, the model asks to confirm → *"yes"* → `create_column_layout` runs with the
resolver's exact points (✓ chip), columns appear, walls heal around them, and the reply reports
the verified post-state. *"draw a section through the staircase"* → cut line proposed → confirm →
`draw_section` builds the live view. *"label the rooms"* → `tag_room_areas` tags every room.
A deliberately wrong point ("no wall found") comes back as an ✗ error chip the model recovers
from; nothing outside the registered vocabulary can be drawn.

## LISP-editorial fallback (Stage 18)

The path that makes Glenley able to do *anything* (`ai-controller.md` §5 LISP-EDITORIAL): when a
request is **outside the tool vocabulary**, the AI edits the located `.lsp` region via
SEARCH/REPLACE diffs instead of refusing (or force-drawing).

- **Canonical script + provenance** (`Ai/LspScript.cs`): each floor/component file exports a
  deterministic `<dwg>.lsp` — every editable object is one fenced, id-tagged block
  (`;;#begin col-1a2b3c4d … ;;#end`) in a strict **entmake dialect** (LINE / LWPOLYLINE / CIRCLE /
  ARC / TEXT, DXF dotted-pair groups, `-3` XData). Glenley identity XData rides along, so a
  recreated wall axis/column keeps its GUID and the healer/sections/readers still recognise it.
  Stairs/components (block references) export **exploded to primitives** so their geometry is
  textually editable; derived content (faces, opening symbols, rooms, hatches, views) is a
  read-only summary because it regenerates from records. Provenance maps: blockId → line range,
  entity handle → blockId; edited entities are stamped with `CARSON_LSP` XData (the reload set).
- **Atomic editor** (`Ai/LspEditor.cs`): model-emitted `<<<<<<< SEARCH / ======= / >>>>>>> REPLACE`
  blocks apply to ONE region only (content-matched inside the block; a miss returns the current
  source to re-sync). The edited region must **parse in the dialect before anything is touched**;
  then: DWG checkpoint (`.ccbak`) → erase everything stamped with the block id (plus the original
  source entities, e.g. the stair's block reference on first edit) → recreate from the text →
  re-stamp → re-heal → save → re-export. **Idempotent by construction** — reapplying replaces,
  never duplicates. The reload parses the dialect in .NET (no async command-line `(load)`), so it
  works on side-loaded floor files and reports synchronously.
- **Router**: the executor tries the tool-call path first; an intent the resolver marks
  `lisp-editorial` steers the turn onto `read_lsp_script` → `read_lsp_region` →
  (user sees the diff, approves) → `apply_lsp_edit(confirm=true)` — the confirm gate is enforced
  in the tool, and mutating tools stay blocked while a clarifying question is open.

Test: `CCLSP` → ground → the block index prints (`wall-…`, `col-…`, `stair-…` with line ranges) and
`2bhk-L0.lsp` appears next to the DWG. In `CCAGENT`: *"make the ground-floor stair's bottom step
line 20mm longer"* (no tool does that) → the AI reads the stair's region, shows the exact diff,
you approve → the stair geometry updates in place; asking it to apply the same diff again is a
clean no-op ("SEARCH not found — already applied"); the `.ccbak` (or host UNDO) restores.

## Cursor context & UX (Stage 19)

The Cursor-grade layer around the executor (`ai-controller.md` §6–§8):

- **@-mentions** (`Ai/Mentions.cs`): `@floor4` / `@floor:ground` / `@L2` attach a full floor read;
  `@room:kitchen`, `@component:stair-core`, `@view:section` attach matching building-index entries;
  `@handle:<id>` attaches the object's entry **plus its canonical `.lsp` region** (provenance).
  Each mention shows an attached/failed chip; the index self-refreshes.
- **`.carsonrules`** (`Ai/ProjectRules.cs`): project conventions next to the host DWG, injected
  into the system prompt every turn (cached by write-time, capped). `CCRULES` creates a starter
  template and opens it.
- **Retrieval** (`Ai/Retrieval.cs`): the index entries most relevant to the request auto-attach
  under a hard per-turn context budget (24k chars), deduped against @-mentions, with a visible
  dropped-count — the prompt never silently overflows.
- **Change preview + Apply/Reject** (19d): a turn that ends in a proposal — a resolver dry-run
  plan (red target stars + a dashed green **ghost of the proposed cut line**) or a `.lsp`
  SEARCH/REPLACE diff — arms an **APPLY / REJECT** bar in the palette. Apply executes exactly the
  previewed plan; Reject discards with nothing drawn.
- **Checkpoints + Restore + Log** (`Ai/Checkpoints.cs`): before a turn's first mutating tool, every
  project floor/component DWG is snapshotted into `.cccheckpoints\` along with the host's
  entity/view state. **RESTORE** (palette button / `CCRESTORE`) reverts the last AI change: files
  copied back (xrefs reload), host entities added since removed, view records dropped.
  `CCCHECKPOINT` takes one manually. The **LOG** panel timestamps every tool run, checkpoint,
  SELF-TEST hand-back, restore and error.

Test: `@floor:ground what walls are there` → mention chip + the floor read scopes the answer.
`CCRULES` → set "internal walls 100mm" → new walls follow it. *"section through the stair"* →
ghost cut line + APPLY/REJECT → Apply cuts it; a checkpoint chip precedes the change and RESTORE
brings the previous state back.

## Hardening & eval (Stage 20)

Reliability + measurement around the executor (`ai-controller.md` §7):

- **Multi-step planning**: a compound request (*"lay out columns on floor 3, then section through
  the core, then label it"*) is split into ordered steps (`TargetFinder.SplitSteps` — then/after-
  that/semicolons/numbered lists, capped at 6) and EACH step is dry-run resolved into a
  **MULTI-STEP PLAN** context block. The executor runs them in order, verifies each mutating step
  against the drawing state, retries a failed step once, and ends with a per-step summary. The
  first actionable step's intent drives the clarify gate and the Apply/Reject preview.
- **Disambiguation policy** (codified in the system prompt, enforced by the resolver + gate):
  ASK when the resolver poses a clarifying question, a singular matches several, or acting would
  require inventing coordinates; ASSUME (stating it) when exactly one matches, a plural covers
  all, or explicit coordinates/handles were given. Never fabricate, never guess.
- **Eval harness** (`Ai/EvalHarness.cs`, `CCEVAL`): a scripted suite in two groups. *Pure* —
  compound-split, diff parsing (malformed fails closed), edit idempotence (a diff cannot apply
  twice), the entmake-dialect gate (arbitrary lisp refused, regions can't be emptied), registry
  guardrails (no free-draw tools, unknown tools refused, `apply_lsp_edit` confirm-gated, mutating
  classification). *Model* — the harness builds a **synthetic model** (level + wall rectangle +
  internal wall + stair) in a BLANK drawing, then asserts exact resolutions: 4 corners, 2
  junctions, a unique stair executes without asking, two stairs force a question, section-through
  proposes a 2-point cut line, gibberish/missing rooms fail closed. On a real drawing the model
  group is skipped (never touches project geometry).
- **Headless runner** (`eval\run-eval.ps1`): loads the plugin into **accoreconsole**, runs
  `CCEVAL` on a blank template copy, greps the `CCEVAL RESULT:` verdict; exit 0 = green — the
  build→test→fix loop of the old repo's headless self-test. Under accoreconsole the plugin skips
  its interactive subsystems (reactors/watcher/ref-edit/swap UI) — they exist for a human editor
  and one of them dies as an uncatchable StackOverflow in the stripped-down core console.

Test: `.\eval\run-eval.ps1` → per-case PASS lines + `CCEVAL RESULT: PASS n/n` →
`HEADLESS EVAL: GREEN`. In AutoCAD: `CCEVAL` on any drawing runs the pure group (model group
skips itself on real projects).

## Ingestion foundation (Stage 21)

The shared machinery every ingestion modality (Stages 22–24: single-line plan, image/photo,
existing DWG) plugs into (`plan-ingestion.md` §1–§2). Principles: **faithful reconstruction, not
redesign**, and **understand before act** — interpret → ghost overlay → user confirms/fixes →
build. Nothing is fabricated, nothing is dropped, the source is never deleted.

- **Calibration** (`Ingest/Calibration.cs`, `CCCALIBRATE`): mm-per-source-unit from two picked
  points + a real distance (unit suffixes: mm/cm/m/ft/in) or from a **dimension entity** (its
  measurement vs. its text). Persisted in the drawing's NOD for the whole ingest session; the
  classifier thresholds and the build step scale through it.
- **Candidate model** (`Ingest/CandidateModel.cs`): a STAGING model of proposed CC objects —
  walls / openings / rooms / columns / furniture — each with a **confidence score**, a
  **back-reference to its source shapes**, and a review status (pending/accepted/rejected).
  `SourceShape` is a pure-data snapshot of one source entity (Glenley-tagged entities are refused
  as source), so the classifier is modality-independent and headless-testable.
- **Classifier core** (`Ingest/IngestClassifier.cs`): layer ⊕ shape ⊕ text + geometry heuristics,
  name-independent — parallel face pairs at a wall-ish offset → `wall(centerline, width)`; small
  filled squares/circles → columns (before wall-pairing, so a square's edges can't read as a tiny
  wall); door-swing arcs → door openings at the hinge; blocks → Type-Catalog roles by keyword
  (windows/doors split out); room-name text → room seeds; single lines on wall-ish layers → LOW
  confidence centerline fallback (Stage 22 supersedes it). Rules are **pluggable per modality**
  (modality rules run before the core) and there is an **AI-assist hook**
  (`IngestClassifier.AiAssist`) for ambiguous shapes — its suggestions are confidence-capped and
  always reviewed. Whatever nothing claims is **flagged "N entities unclassified — review"** and
  kept, never dropped.
- **Dry-run overlay** (`Ingest/IngestOverlay.cs`): every candidate as a **transient ghost** over
  the source (yellow pending / green accepted / magenta under review, label = id + confidence;
  unclassified shapes get a red X). Rejecting removes the ghost — nothing else ever existed.
- **Build + verify** (`Ingest/IngestBuilder.cs`, `CCINGESTBUILD`): checkpoint (Stage 19), then
  accepted candidates only, in dependency order — walls (`WallBuilder.CreateAxis`), columns,
  openings (`FindHostWall` on the just-built walls; swing-arc hinges shift half a width to sit
  between jambs), **one Stage-3 `HealAll`** over the network, rooms through the Stage-9 machinery
  (given boundaries directly; text-label seeds traced interactively), furniture via
  `PresetRouting` → `ComponentStore`. Source layers map to `LayerStandards` roles
  (EXT-/INT-WALLS by hint or width). The **verify pass re-reads the drawing** and reports per
  kind what actually resolved, lists what could not build and why, and restates the unclassified
  flag. Non-mm sources are scaled about (0,0) into true-size mm (reported).

Test: `CCINGESTTEST` → listing shows W/C/O/R/F candidates + 1 unclassified squiggle →
`CCINGESTREVIEW` (accept, or fix a width) → `CCINGESTBUILD` → CC walls heal, the door cuts in,
the KITCHEN room records + tags, the sofa places; the squiggle stays flagged. Headless: the eval
suite feeds a hand-built candidate model through accept → build → verify and proves a rejected
candidate leaves nothing behind (`.\eval\run-eval.ps1` → `HEADLESS EVAL: GREEN`).

## Single-line plan → CC (Stage 22)

The first real ingestion modality on the Stage-21 pipeline: a plan drawn as wall **centerlines +
dimensions + text labels** becomes CC double-line walls, rooms and openings — faithful
reconstruction, dry-run first. One pure-geometry modality rule (`Ingest/SingleLine.cs`,
`SingleLineNetworkRule`) does the whole network analysis over `SourceShape`s, so it is
eval-testable headlessly:

- **Network**: every fed line/polyline is a centerline (the user selected them as the plan).
  Segments are split at crossings and T-touches, endpoints snapped into nodes, and **facing gaps
  between collinear free ends bridged** — a gap in a centerline is a door/window the drafter left,
  not two separate walls, so the wall runs continuous and the loop still closes.
- **Walls**: planar faces are enumerated (interior loops vs. the outer face); an edge bordering
  the outside becomes `EXT-WALLS`, edges between rooms `INT-WALLS`; collinear same-role runs merge
  into ONE wall chain straight through T-junctions (the Stage-3 healer resolves the junctions).
  Thickness: the chosen defaults (prompted, e.g. 230/115), overridable per wall in the review —
  and a **thickness-range dimension (50–600 mm) near a wall sets that wall's width** directly.
- **Dimensions**: every other linear dimension is matched to the two wall nodes it spans and
  **verified against the drawn geometry**; the dry-run listing reports
  `dimensions: n/n linear dimension(s) match the drawn segments (max deviation …)` — and calls
  out every mismatch — BEFORE anything is built.
- **Rooms**: each enclosed loop becomes a room candidate whose boundary is the centerline loop
  **inset by half of each bordering wall's width** (it matches the double-line faces the build
  draws), **named from the text label inside it** (type from the same keyword map the core
  classifier uses); unlabeled loops are flagged. Built through the Stage-9 machinery.
- **Openings**: each bridged gap becomes a door/window candidate — a **matching swing arc**
  (radius ≈ gap) or a window block nearby confirms the family at high confidence; a bare gap
  defaults by width at low confidence, flagged to confirm in review. Walls with no gap or symbol
  stay solid (add openings later with `CCDOOR`/`add_door`).

`CCTRACE` (alias `CCFROMSINGLELINE`) drives it: Selection or Layer mode (dims/labels/arcs/blocks
around the plan's extents are swept in automatically), thickness prompts, then the standard
review → build → verify. Rejecting everything still leaves the source untouched.

Test: `CCTRACETEST` → 9 wall chains (4 EXT + 5 INT), 4 door candidates (2 arc-confirmed, 2 bare
gaps), 5 rooms named LIVING / KITCHEN / BED ROOM / MASTER BED / TOILET, `dimensions: 4/4 …
match` → `CCINGESTREVIEW` → `CCINGESTBUILD` → double-line walls with clean junctions, doors cut
in, named+tagged rooms. Headless: the eval traces + builds the same 2BHK
(`.\eval\run-eval.ps1` → `HEADLESS EVAL: GREEN`).

## Image / photo plan → CC (Stage 23)

A raster plan (photo, scan, screenshot) becomes **scaled** CC objects. The Phase-4 vision LLM
only **vectorizes** — everything after that is deterministic code on the Stage-21/22 pipeline,
and nothing is built until the user accepts:

- **Underlay + mandatory calibration** (`CCFROMIMAGE`): the image is attached as a raster
  underlay at a nominal size, then calibration is REQUIRED — pick two points spanning a known
  distance, or accept the scale the **printed dimensions** imply. Scale is the **median** of
  every printed dimension's mm ÷ pixel span (one mislabelled dimension can no longer poison the
  drawing), and feet-and-inches (`27'-0"`, `5'-4"`) are parsed by the TOOL — never trusting the
  LLM's arithmetic. The underlay is rescaled in place to true millimetres (1 unit = 1 mm), so the
  candidate ghosts — and later the built CC objects — land exactly ON the image.
- **Vision vectorizing** (`Ingest/ImagePlan.cs`): a strict JSON-only prompt asks for wall
  CENTERLINES (gaps left where doors/windows interrupt), **room boxes** (every named room's
  rectangle + its written size string verbatim, e.g. `9'-4" x 10'-6"`), opening/column/furniture
  points with pixel sizes and — for doors — the hinge + swing points, room labels, and every
  printed dimension **verbatim** (the tool re-parses the strings). All in raw image pixels,
  reconstruct-only-what's-visible. The reply is parsed fail-closed (prose/garbage refused).
- **Room boxes recover the walls the trace missed** (`ImagePlan.SynthesizeWalls`): a busy
  hand-drawn photo defeats the stroke-by-stroke wall trace, and before this pass a missed wall
  meant the room silently vanished — the staged plan came out unlike the sketch. Now every room
  box's edges are wall claims: they are deduped against the traced walls along each grid line
  (only the genuinely missing runs are DRAFTED — "draw every wall mentioned, drop the ones
  already there"), a door-sized hole beside traced wall is left open for the network's bridge,
  and a drafted wall that tees into a door hole closes it (an opening cannot sit across a
  T-junction; the door survives as the AI-read opening candidate). A sloppy box edge — the
  vision hugs inside faces/text extents, hundreds of mm off — SNAPS onto the traced wall it
  means (up to 500 mm, never more than 30% of the room's own span), two rooms' shared edge read
  twice MERGES into one wall, and a run that merely shadows a traced wall on a parallel line is
  suppressed — no drafted double walls, no sliver rooms fenced between them. All tolerances are
  real millimetres at the calibrated scale, not pixel counts. Drafted runs are flagged in the
  dry-run listing and their wall candidates are capped at 0.65 confidence — the review must
  look at them. Room names ride along: a box with no label inside gains one, so the loop still
  comes out named.
- **The written room sizes win** — each parsed `A x B` size becomes a pair of PlanRectify
  constraints between the box's (grid-snapped) edges, so the mentioned sizes drive the wall grid
  exactly like witness-line dimensions. The sizes also feed the scale median (a room span is
  wall-to-wall by construction, anchoring better than a dimension traced arrowhead-to-text).
  After the solve, every written size is **verified against the staged grid**: a room the solver
  could not bring to its written size shows a `ROOM SIZE MISMATCH: '<name>' …` note in the dry
  run — never staged silently small.
- **Printed dimensions drive the geometry** (`Ingest/PlanRectify.cs`): a hand-drawn plan is
  skewed and its spans wobble, so the rectifier clusters the wall endpoints into a rectilinear
  grid (squaring the skew) and then treats each printed dimension as a 1-D constraint that sets
  the grid-line spacing — the **printed numbers win over the traced pixels**. Walls, rooms,
  openings, columns and labels all read the same remapped map so they move onto the true-size
  grid together. A dimension that contradicts an already-pinned span is reported as a
  `DIMENSION CONFLICT`, never silently forced.
- **Structuring is Stage 22**: the centerlines run through the same network rule — junctions,
  gap-bridging, loops → rooms named from the labels, EXT/INT roles — and the AI's point
  classifications land as confidence-capped candidates (`ImagePointsRule`): legible wall
  thicknesses override chain widths, an AI door that coincides with a bridged gap **confirms**
  that candidate (and the AI's family wins — a gap the network guessed "door" becomes a window
  if the vision pass saw a window), unknown roles stay for review. A bare gap in an **exterior**
  wall with no swing defaults to a **window**, not a door.
- **Doors open into the room** (`Ingest/DoorSwing.cs`): the build no longer hard-codes the hand.
  Every door leaf is oriented to swing INTO a room (never into a wall or out of the building) and
  hinge next to the nearest perpendicular wall; the AI's hinge/swing read (or a single-line swing
  arc) only disambiguates what the geometry leaves open.
- **Scale sanity check**: every printed dimension is also verified against its span — a
  disagreement shows as `DIMENSION MISMATCH: …` in the dry-run listing, and a plan with no
  printed dimensions gets an explicit `SCALE WARNING`.
- The LLM call reuses the Stage-14 plumbing (`LlmClient.ChatTurnAsync` with an image content
  block; subscription/API auth, retry, refresh) and is the ONLY non-deterministic piece — the
  whole rest of the modality is eval-tested headlessly with canned vision responses.

Test: `CCFROMIMAGE` → pick a plan photo → calibrate → ghosts on the image → review → build at
real mm. Without a key/photo: `CCIMAGETEST` runs the same pipeline on a canned response —
`Simple` (5 walls, 2 named rooms, a confirmed door + a window, a column, a bed, `dimensions: 1/1
… match`), `Rectify` (a skewed room the printed 6000×4000 dimensions square to a true
rectangle) or `Rooms` (an UNDER-TRACED plan: the missing BED/KITCHEN wall is drafted from the
room boxes, the written sizes pull the interior wall 200 mm onto the true grid, and KITCHEN —
named only by its box — still comes out a named room). Headless: `.\eval\run-eval.ps1` →
`HEADLESS EVAL: GREEN` (feet-and-inches parsing, written-size pairs, median scale,
dimension-driven rectify, missed-wall drafting with the door hole kept open, door swing and the
exterior-gap→window rule all asserted).

The chat palette can also take an image directly (**+IMAGE** button or paste): the model sees
it, and `ingest_image_plan` runs this same pipeline on the attached image from natural language
("import this plan") — scale still mandatory, nothing built until the user reviews.

## Adopt an existing DWG (Stage 24)

The last modality: a "dumb" DWG — arbitrary lines/blocks/hatches/text on arbitrary layers, drawn
in vanilla CAD — reverse-engineered into CC smart objects so it becomes sectionable, furnishable
and AI-editable. Same pipeline, no new principles: faithful reconstruction, everything reviewed,
unrecognized content flagged and kept.

- **Recovery is the shared classifier** (`CCADOPT`, All/Selection/File): double-line walls from
  parallel-line pairs at a consistent offset (their **measured** width, name-independent),
  single-line walls via the Stage-22 fallback, columns from filled squares/circles, doors from
  swing arcs, windows/furniture from blocks by keyword, room names from labels — plus
  `CCCALIBRATE` when the source units are unknown.
- **Structure is a post-pass** (`Ingest/Adopt.cs` `AdoptPlanRule`, running AFTER the core rules
  over the recovered centerlines, on the same `CenterlineNet` machinery Stage 22 uses):
  collinear same-role/width runs **merge into one wall** through T-junctions and across opening
  gaps (a door then hosts mid-wall, not at a stump end); EXT/INT is decided by **loop
  adjacency** (outside↔room = exterior), beating any layer-name guess; enclosed loops become
  rooms — upgrading the label-seeded candidates with a real half-width-inset boundary; a gap
  that agrees with a swing-arc opening **confirms and recentres** it (the chord is dropped so
  the build doesn't hinge-shift an already-centred door); dimensions verify the recovered
  geometry; and the dry-run reports the **source-layer → LayerStandards map**.
- **Idempotent re-runs** (`AdoptDedupe`): candidates matching already-built CC objects (walls by
  centerline+width, openings/columns/furniture by position, rooms by containment) are rejected
  with a note — adopting the same drawing twice builds nothing the second time, and the source
  geometry is never deleted either way.
- The refactor that pays twice: Stage 22's graph internals (split/snap, gap bridging, planar
  faces, chains, loop inset, dimension verification) moved to `Ingest/CenterlineNet.cs`,
  shared verbatim by the single-line reader and the adopter.

Test: `CCADOPTTEST` → 9 merged walls (4 EXT @230 + 5 INT @115, measured), 4 doors (2 confirmed
by swings), 5 rooms named from the labels, the column recovered, `MYSTERY-01` flagged
unclassified, `dimensions: 4/4 … match`, a layer-map note → `CCINGESTREVIEW` → `CCINGESTBUILD`
→ clean healed junctions. Run `CCADOPT` again: every candidate reports *already adopted —
skipped* and the build plan is empty. Headless: `.\eval\run-eval.ps1` → `PASS 44/44` →
`HEADLESS EVAL: GREEN`.

## Architect Brain — toggle, persona & rules KB (Stage 25)

The first Phase-6 stage (`architect-brain.md` §1–§2): an opt-in **"think like an architect"**
mode. The **brain icon** in the chat palette toggles it per session (off by default — normal
mode stays the deterministic executor/finder). On:

- The **architect persona wraps** — never replaces — the executor system prompt, so the tool
  discipline (dry-run, confirm gates, no free-draw) survives the mode switch. Doctrine baked in:
  **advisory** (recommend/rank/critique, never auto-redesign — proposals still go through
  dry-run → user confirm → deterministic tools), **grounded** (judge only the real plan via the
  drawing summary and Stage-16 floor reads, never an imagined one), **cited** (every judgement
  names the KB rule `[ID]` it applied plus the measured value it was checked against).
- The **rules KB** is data, not code (`Ai/architect-rules.json`, embedded): ~25 rules across the
  §2 categories — staircase placement/geometry, circulation, adjacency, offsets/setbacks/
  clearances, room sizes & daylight, structural — each with a citable id, human guidance, and the
  checkable numbers (`min_width_mm: 900`) the Stage-26/27 analysis engines will consume from the
  same source. `CCBRAINKB` seeds an editable per-machine override in
  `%LocalAppData%\CarsonCore\architect-rules.json` — extend it **without recompiling**; parsing
  fails closed (garbage, id-less or duplicate-id rules refuse to load), while a broken override
  file falls back to the built-ins with a visible KB NOTE in the prompt.

Non-goals honoured: no circulation graph or placement scoring yet (Stages 26–27), no
propose-and-place (28) — the brain reasons from the KB rules + the geometry it reads.

Test: open `CCAGENT`, click the brain icon (a note confirms the mode) → ask *"how wide should a
residential stair be, and is mine wide enough?"* → the answer reads the real stair via the floor
read and cites `[STAIR-01]` with your measured width. Toggle off → the same question gets the
plain executor's factual answer, no persona. `CCBRAINKB` → add a rule with a new id → next
message uses it — no rebuild. Headless: the eval's `brain:` cases prove the KB covers every §2
category, the stair rule carries its citable 900 mm value, the toggle swaps the prompt cleanly,
a file rule extends the KB, and garbage fails closed.

## Circulation & connectivity analysis (Stage 26)

The first Phase-6 **analysis engine** (`architect-brain.md` §3): a deterministic answer to *"is
circulation possible from every room and the staircase?"* — pure code over the Stage-16
`FloorModel`, no LLM anywhere in the measurement.

- **Graph**: nodes = the outside world, every Stage-9 room, the stair; edges = Stage-4 doors,
  resolved onto their Stage-3 wall masters. Each door probes a point just inside each wall face
  and asks which room boundary contains it — an exterior door whose far side is in no room is an
  **entrance**; an interior door-side no room covers goes to one honest `(untraced space)` node
  (reported "unknown", never fabricated as connected). The stair links to the room it stands in —
  the floor's vertical circulation landing.
- **Checks** (each violation cites its KB rule): reachability from the entrance to every room
  [CIRC-01]; **widest-bottleneck routing** — the narrowest door/corridor along the *best* route,
  per room (Dijkstra maximizing the minimum width; a corridor's own width binds routes passing
  through it); room-through-room routing with the **en-suite exception** (a toilet off its own
  bedroom is allowed) [CIRC-01]; corridor width vs the KB minimum [CIRC-02]; dead-end corridors
  [CIRC-03]; door widths vs the new KB rule [CIRC-05] (entrance 900 / internal 750 / toilet 700);
  stair reachability per floor [CIRC-04] + a multi-floor vertical-link summary [STAIR-06].
  Thresholds are read from the **same editable KB** the persona quotes — retune
  `architect-rules.json` and the engine follows, no recompile.
- **Plumbing**: the pure engine (`Circulation.Analyze(FloorModel, kb)`) never touches the
  database; `CirculationRunner` reads floors through the Stage-16 reader (cross-xref), aggregates
  the multi-floor stair view and ghost-highlights failing rooms/doors transiently. Exposed as
  `CCCIRC` and as the read-only `analyze_circulation` tool; the Architect Brain persona now
  directs reachability/width questions to the tool so the brain quotes measured numbers, never
  estimates. Sample plans live in one shared table (`CirculationSample`) used by both
  `CCCIRCTEST` and the eval.

Non-goals honoured: no placement scoring or adjacency matrices (Stage 27), no recommendations
UI (Stage 28).

Test: `CCCIRCTEST` → five sample reports: the healthy 2BHK (all 5 rooms + stair reachable, zero
violations, toilet marked *en-suite: allowed*), the blocked bedroom (`UNREACHABLE` + [CIRC-01]),
the through-room plan ([CIRC-01] naming the bedroom reached only via another bedroom), the
800 mm corridor ([CIRC-02], and the room behind it bottlenecked to 800), the dead end
([CIRC-03] + [CIRC-01]). On a real project: `CCCIRC`, or ask the brain *"is every room
reachable?"* → `analyze_circulation`. Headless: the eval's `circ:` cases assert all of the
above plus a drawing-backed plan (walls + hosted doors + stored rooms at x≈100000) analyzed
through the real Stage-16 reader.

## Placement scoring + adjacency + clearances (Stage 27)

The engines that answer *"where should the staircase go / is this a good spot?"*
(`architect-brain.md` §2–§3) — all pure code over the Stage-16 `FloorModel`, thresholds from the
same editable KB the persona cites:

- **Placement scoring** (`PlacementEngine.Score`): each candidate location gets a per-aspect
  breakdown with measured values — *location* (public + reachable room, via the Stage-26 graph;
  a private bedroom scores 0 [STAIR-05]), *centrality* (distance to the doors' centre of mass),
  *fit* (the footprint, either orientation, inside the room + wall margin), *openings* (blocking
  a door/window is fatal [STAIR-07]), *grid alignment* (clustered column lines [STRUCT-01]) and
  *vertical stacking* (over the other floors' stairs [STAIR-06]). Aspects the plan can't evidence
  (no columns, no other floors) are **excluded from the total, never awarded** — a score contains
  no invented evidence. `PlacementEngine.Candidates` **generates** ranked wall-adjacent positions
  in reachable public rooms (Stage 28's raw material); it ranks, it never places.
- **Adjacency check** (`AdjacencyCheck.Run`): the KB gained a machine-readable
  **desired-adjacency matrix** per building type (`"adjacency"` in `architect-rules.json` — data,
  editable, no recompile): `near` pairs satisfied by a shared wall or connecting door, `no-door`
  pairs violated by a direct door (toilet → kitchen). Door topology comes from the Stage-26
  graph, never re-derived; pairs whose room types are absent report *not applicable* instead of
  being judged.
- **Clearance/offset checks** (`ClearanceCheck.Run`): **door swings** — the leaf, hung from the
  real wall face, must sweep 90° inside some room on some hinge (only a door blocked on every
  side and hand is flagged, since a drafter can flip the hand) [CLR-02]; **sliver wall offsets**
  under the KB minimum [CLR-04]; **plot setbacks** measured to a site polyline (closed, on a
  SITE/BOUNDARY/PLOT layer — the reader now captures it) when one exists, never invented
  [CLR-01]; **furniture gaps** from the real catalog footprints the reader now resolves
  (unknown types stay 0×0 and are skipped, not guessed) [CLR-03].

The brain drives all three through the read-only `check_adjacency` / `check_clearances` /
`score_placement` tools (the persona directs design questions to them), and the user through
`CCDESIGNCHECK`. Samples live in `PlacementSample`, shared by `CCPLACETEST` and the eval.

Non-goals honoured: no chat recommendation flow, no propose-and-place (Stage 28) — every
engine analyzes and ranks only.

Test: `CCPLACETEST` → the stair scoring shows the central hall spot beating the
bedroom-window spot with the why (the loser's breakdown reads *inside private 'Bedroom 2'
[STAIR-05]* and *BLOCKS the 1200 mm window [STAIR-07]*); ranked auto-candidates all land in
public rooms; the bad-kitchen plan flags *toilet opens directly into the kitchen* [ADJ-02] and
*kitchen not near dining* [ADJ-01]; the clearance samples fire [CLR-02] (900 door in an
800-deep store), [CLR-04] (300 mm sliver), [CLR-03] (400 mm sofa gap) and [CLR-01] (900 mm
setback) — and the healthy 2BHK stays clean. Headless: the eval's `place:` cases assert each of
those literally.

## Architect Brain advisory loop + propose-and-place (Stage 28)

The stage that makes "think like an architect" usable (`architect-brain.md` §4) — the loop is
the LLM's (scripted by the persona), the two steps it must never improvise are deterministic:

- **Advisory loop** (brain on): for a design question the persona runs *read (Stage-16) →
  analyze (Stages 26–27 engines) → apply the KB → answer with a VERDICT + why (rule [ID] +
  measured value) + pros/cons + alternatives*. "Is circulation possible from all rooms?" comes
  back as a grounded yes/no with the failing room named — straight from
  `analyze_circulation`'s report, never estimated. **Proactive critique** is licensed: a
  violation the engines surface that touches the request gets flagged with its rule id, asked
  or not.
- **Propose** (`propose_placements` / `CCPROPOSE`): ranked candidates (Stage-27 generation, or
  explicit points) become **dry-run ghosts** — footprint rectangles + centres, transient,
  alive while the user decides — plus the deterministically rendered brief
  (`Advisor.Brief`): recommendation with the full per-aspect breakdown, pros/cons derived from
  the scores, alternatives with their weakest aspect. The proposal is a **session**
  (`ProposalSession`, like the ingest candidate session): nothing exists in the drawing.
- **Confirm → act** (`place_proposal` / `CCPROPOSEPICK`): three gates — a session must exist,
  the option must be one of its numbers, `confirm=true` only after the user's explicit pick.
  The placement runs through the SAME engines the executor wraps (`StairCommands.CreateStair` /
  `ColumnCommands.PlaceColumn`) at the option's exact stored coordinates — never re-derived —
  routed into the floor file when the floor is file-bound, checkpointed (palette turns
  checkpoint automatically before the mutating tool; `CCPROPOSEPICK` takes one itself), and the
  engine's own message is returned verbatim. Success closes the session; refusals keep it.

Non-goals honoured: no auto-generation of layouts — recommendations and confirm-gated single
placements only.

Test: brain on → *"where should the staircase go?"* → the brain runs `propose_placements`,
2–3 ghost rectangles appear, and the reply reads as a recommendation citing reachability /
centrality / clearance with scores — nothing built (`CCPROPOSECLEAR` or a new proposal
discards). Reply *"build option 2"* → `place_proposal` places that exact ghost as a real stair;
RESTORE undoes it. *"Is circulation possible from all rooms?"* → a yes/no naming any failing
room with its measured width. Headless: the eval's `advise:` cases assert the brief's contents,
all three gates (no session / no confirm / bad option — each refuses and teaches), and the
drawing-backed flow at x≈120000: propose builds nothing, the confirmed pick builds exactly one
stair whose path midpoint equals the stored option point, and the session closes.

## Generative residential layout + plan critique (Stage 29)

*"Design a 2BHK"* no longer yields an LLM-improvised equal grid (the field failure this stage
fixes): the palette routes residential briefs (1–4 BHK) through a **deterministic layout
engine**, and a **deterministic critic** scores any plan's design quality.

- **Program synthesis** (`ResidentialProgram`): the brief (bhk, optional footprint / toilets /
  extras balcony·study·utility) expands into an explicit room program from an authored standards
  table — target areas, minimum sizes (consistent with KB ROOM-01, eval-asserted), preferred
  proportions, zone (public/private/service), daylight and plumbing traits, en-suite attachment
  as data. The table is the per-room-type design knowledge the LLM previously improvised.
- **Layout solver** (`LayoutSolver.Solve`): a zoned two-band guillotine — public band (living |
  dining hub | kitchen with the utility carved off its front) along the entrance edge, a
  ≥1000 mm corridor spine, private band (master at the corner, ONE wet toilet column beside it —
  cells back-to-back, the common WC on the corridor, en-suites doored from their bedrooms — then
  bedrooms/study; the band depth always fits its tallest room minimum). Doors (incl. wide cased
  openings for the open living↔dining↔corridor connections) and windows (every habitable room
  lights from its own frontage; wet rooms get ventilators) are placed with jamb/hosting safety
  margins. Pure arithmetic — no RNG, no LLM: the same brief always solves to the identical plan.
  Fail closed: an impossible footprint or program throws teaching the derived minimum, and the
  solver **re-reads its own output through the critic and refuses to stage a FAIL**.
- **Staging, never building**: the solved plan becomes ACCEPTED candidates in the standard
  ingest session (`generate_layout` / `CCLAYOUTTEST`) — ghosts + listing; adjust via
  `ingest_review`/`ingest_stage`; materialize only via the confirm-gated `ingest_build` (walls
  healed, openings hosted, rooms recorded — no detect_rooms needed). A successful generated
  build appends the QUALITY GATE instruction to run the critique. `generate_layout` refuses to
  discard an unbuilt staging session unless `replace=true`.
- **Plan critique** (`PlanCritique.Run`, `critique_plan` / `CCCRITIQUE`): deterministic and
  scored (PASS/WARN/FAIL, 100-point scale): **grid-itis** — habitable rooms of different
  programs at near-identical sizes, the signature of a machine-made grid — FAILs; stretched
  **proportions** vs the program table warn; missing **daylight** (ROOM-02: exterior frontage +
  a window or balcony door) FAILs for bedrooms/living; **scattered plumbing** [ADJ-04] and
  **bedroom-off-living zoning** [ADJ-03] warn; circulation / adjacency / clearance violations
  from the Stage 26–27 engines roll up into the same report. Every finding carries the measured
  value and the fixing call; FAIL points ghost-highlight.

Non-goals honoured: residential briefs only (anything else refuses with the manual draw_wall
route), rectangular envelopes, no walk-in store yet (teaching error), one floor per call
(setup_project still owns the multi-storey structure).

Test: `CCLAYOUTTEST` → the sample 9600×8600 2BHK stages as ghosts (living largest, entrance +
cased corridor opening at the hub, kitchen+utility at the wet end, master en-suite back-to-back
with the common WC, every habitable room windowed); `CCINGESTREVIEW` → `CCINGESTBUILD` →
`CCCRITIQUE` reads PASS. In the palette: *"design a 2BHK"* → `generate_layout` stages the plan
and the reply walks the rooms; after the go-ahead + build, `critique_plan` runs. Headless: the
eval's `layout:`/`critique:` cases assert the program table's KB-consistency, every room at or
above its floor, zero circulation violations, the anti-grid size spread, the back-to-back wet
column, per-room windows, opening-hosting safety, determinism, fail-closed briefs — and that the
critic PASSes the solver's own output while FAILing a naive equal grid by name (grid, daylight,
plumbing, zoning).

## Layout variants + the generated stair (Stage 34)

Two asks from the field: *"it generates one plan only — make it iterative so it doesn't spit
out the same arrangement every time"*, and the staircase belongs in a generated duplex floor.

- **`generate_layout` variants (0–5).** The same brief + variant is still ALWAYS the identical
  plan (determinism is the whole point of the engine), but each variant is a genuinely
  different arrangement: odd variants **mirror the plan left↔right** (the living corner swaps
  sides — a reflection preserves every area/min/hosting margin, so all invariants survive),
  and `variant/2` picks the **furnishing arrangement set** (the Stage-10 solver's variants).
  Every variant passes the same validation + self-critique. The tool reply names the variant
  and teaches the next one; the palette regenerates with `replace=true variant:n+1` when the
  user asks for another option — never claiming variety by re-running the same one.
- **Extras `stair` — the duplex floor's staircase.** A generated floor with extras `stair`
  stages the required standard U staircase (S-labelled candidate in the review). The exact
  spot is chosen DURING THE BUILD by the shared stair site validator — now **region-scoped to
  the generated shell** (`CreateStairAuto` with a window), so the stair lands on this plan's
  exterior wall, never on whichever other building in the drawing owns a longer one. Furniture
  candidates overlapping the stair core are refused with a note instead of drawn through it.
  Never added uninvited — a single-storey flat has no internal stair.

Test: in the palette, *"design a 2BHK"* → then *"show me another option"* → the assistant
regenerates with `variant:1` and the plan mirrors; *"another"* → the furnishing re-arranges.
A duplex brief (extras `stair`) stages the S candidate and the build reports the stair sited
against the generated shell. Headless: the eval asserts same-variant determinism, the variant-1
mirror, the variant-2 furnishing change, variants 3–5 passing the self-critique, and the
extras-stair build landing inside the generated shell (x≈270000).

## Field fixes round 4 — no duplicate furniture, plan copy, door/dim colors (Stage 33)

Two field reports, three engine changes:

- **Re-building never doubles furniture.** The field failure: the user had a built plan, asked
  to shift it to the ground floor, deleted the walls but kept the furniture — and the rebuilt
  plan placed a second copy of everything (two WCs per toilet, two sofa sets). `ingest_build`'s
  furniture step now checks every candidate's footprint against the drawing's EXISTING
  components: an overlapping piece of the same family is **adopted** (the candidate resolves to
  the existing record, which is re-homed into the new room — idempotent, and the report says
  "adopted, not duplicated"); an overlapping piece of a different family **refuses** with the
  fix ("an existing wardrobe already occupies this spot — keep it, or delete_objects…"). The
  user's furniture is never deleted, and nothing is ever drawn on top of it.
- **`copy_objects` — the plan moves between files without redrawing.** The agent redrew
  because it had no copy capability. The new tool snapshots the CC model inside a window
  (walls with whole centerlines, their doors/windows, rooms, furniture) and reconstructs it
  through the standard engines — healed walls, re-hosted openings, tagged rooms, room-linked
  furniture — in another **floor file** (`to:` a manifest floor by name/file/level; source and
  target each resolve through the Stage-13 xref routing) or at another spot (`dest_x/dest_y`).
  Copying onto itself is refused; columns/stairs are counted in the reply (parametric — not
  copied); the **source is never deleted** — a move ends with a user-confirmed
  `delete_objects`. The palette rule names this flow for every "shift/move the plan" intent.
- **Door + dimension colors.** A-DOOR goes brown (ACI 34 — woodwork, not cyan plumbing) and
  A-DIMS yellow (ACI 2 — red dimension strings read as markups). Room labels are untouched.
  `CCLAYERSYNC` upgrades existing drawings.

Test: build a plan, delete the walls but keep furniture, re-generate + build the same brief:
every kept piece is adopted (report says "already existed — adopted, not duplicated"), no
doubles. Ask the palette to *"move the plan into the ground floor"*: `copy_objects` reproduces
it in the floor file (source intact) and the reply reminds about the confirmed delete.
`CCLAYERSYNC` turns doors brown and dimensions yellow. Headless: the eval's Stage-33 cases
assert the adopt/refuse/build triage against pre-placed components, the copy round-trip (walls/
opening/room/furniture re-created at the destination, source kept, onto-itself refused), and
the palette table.

## Field fixes round 3 — orientation, presets, drafting polish (Stage 32)

Seven field complaints against the built Stage-31 output, each traced to an engine defect:

- **The orange room boundary is hidden.** The A-AREA polyline crosses every door/cased opening,
  so on screen it read as "the wall is still there". A-AREA is now **off by default** (the
  boundary stays in the drawing for the tools); `CCLAYERSYNC` re-hides it in existing drawings.
  Visibility only ever syncs in the quieter direction — a layer the user turned off is never
  force-shown.
- **The back-to-wall orientation contract.** Fixture/furniture symbols draw their BACK on the
  local +Y side (headboard, sofa backrest, WC cistern, basin tap), but the solver rotated
  wall-placed pieces by the bare edge angle — pressing the FRONT to the wall: the field's
  "toilet seats 180° rotated", basins facing the wall, bed heads off the wall. Every wall-based
  rule (AgainstWall / WallMounted / CounterRun / Corner / bed-Centered) now rotates by edge
  angle + π, perimeter chairs face their table, and the contract is documented in
  `ComponentCatalog`/`FurnishingSolver`. Beds sit with their headboard ON the wall.
- **Tags are glyph-safe.** simplex.shx has no ×/² — they rendered as `?`. Dims read
  `3.60 x 4.20 m`, areas `18.27 sq.m` (ASCII only, asserted by the eval).
- **Dims prefer the 0.5 m grid.** Slice widths, the public band depth, the toilet column and
  the kitchen's clear depth land on 500 mm multiples when the program's minima allow —
  `2.63 x 4.43` becomes `2.5 x 4.5`, a dimension a builder sets out. The preference is SOFT:
  if rounded dims cannot satisfy the minima or the self-critique, the exact dims ship with a
  note ("rounding preference was dropped").
- **The preset library is a system, not a one-drawing import.** Learned presets live
  per-drawing, so fresh drawings fell back to procedural squares even though the user owns a
  beautiful library. `CCLIBIMPORT → File` now remembers the library machine-wide
  (`%LOCALAPPDATA%\CarsonCore\preset-library.txt`); every furnish/generate/build entry point
  auto-imports it into a drawing that has no presets yet (never headless — the eval stays
  deterministic). The name router learned the kitchen vocabulary (sink, hob/stove/cooktop,
  fridge, wardrobe, mirror, shower, TV, shoe rack, showcase…), and a library block routed to
  `kitchen-counter` **replaces the itemized base-run/sink/hob/overheads** in the kitchen
  template (the fridge stays separate) via preset-only template items.
- **Furnishing draws in a skin tone.** A-FURN/A-FLOR-FIXT/A-EQPM default to ACI 31 (warm tan)
  — white furniture merged into the white walls. `CCLAYERSYNC` upgrades existing drawings.
- **`CCPRESETROT` teaches a preset its facing.** A library block's authored orientation is
  arbitrary and raw linework cannot reveal its front — so the user picks a placed preset and
  turns it a quarter at a time; the correction persists WITH the preset (footprint W/D swap
  under odd quarters, preview + all placed instances redraw, stored in the NOD record).

Test: `CCLAYOUTTEST` → build: bed headboards and WC cisterns against their walls, tags read
`Kitchen 2.50 x 4.50 m` style with no `?`, no orange boundary lines, furnishing in the warm
tone. `CCLIBIMPORT → File` a library, then `generate_layout` in a NEW drawing: the presets
auto-load (the tool reply says so) and a kitchen-counter preset replaces the itemized run;
`CCPRESETROT` on a wrong-facing preset fixes every instance and persists. Headless: the eval's
Stage-32 cases assert the WC/chair orientation math, the 0.5 m grid on the sample 2BHK, the
RotDeg persistence + footprint swap, the kitchen preset-preference expansion, the remembered
library round-trip, the router vocabulary, and the hidden-A-AREA + skin-tone palette contract.

## Field fixes round 2 — drafted-plan polish (Stage 31)

Five field complaints against the user's hand-drafted reference, each fixed in the engine:

- **Cased openings are OPENINGS.** Candidates carry an opening `TypeKey`; the generated
  living↔dining and hub↔corridor connections build as the `opening` door type (jamb reveals
  only — no leaf, no arc) instead of absurd 1.2-1.5 m single-swing doors, and the balcony
  french door builds as `double-swing`. `ingest_stage` accepts `type_key` so review fixes can
  request them too.
- **Tags read like a drafter wrote them.** Room NAME alone (type only when unnamed — never
  "Master Toilet · Toilet / Bath"), second line `3.60 × 4.20 m` for rectangular rooms (the
  builder's number) with the area only for irregular shapes, height 1.5×AnnotationScale (was
  2.5×), SIMPLEX drafting font via the new `CARSON-ANNO` text style.
- **The drafted palette.** A-FURN/A-FLOR-FIXT/A-EQPM/A-ANNO default to white (7) so furnishing
  and labels read as quiet linework; doors stay cyan, glazing blue. `EnsureLayer` remains
  creation-only — the new `CCLAYERSYNC` command re-applies the standard palette to an EXISTING
  drawing's standard layers on demand.
- **Furniture follows a moved wall.** `RoomBuilder.RefreshDb` (every heal + both edit_wall
  paths) now re-homes ONLY the pieces whose footprint fell outside the re-synced boundary —
  through the furnishing solver, with door swings and the room's still-valid pieces as
  keep-outs. Deleted furniture stays deleted (no template re-solve), unmovable pieces stay put
  and are REPORTED in the tool result/editor ("no clear spot for fridge — move or delete it
  manually").
- **The balcony is outside.** The exterior loop notches around the balcony: the living↔balcony
  line becomes the real 230 exterior wall carrying the french door, and the balcony's open
  west+front edges carry a 100 mm railing.

Test: regenerate the sample 2BHK (`CCLAYOUTTEST` → build): cased gaps between living/dining/
corridor, a railed balcony outside the envelope, clean `name + L×W m` tags in SIMPLEX.
`CCLAYERSYNC` on an older drawing flips furnishing/labels to the drafted palette. Ask the
palette to shift a furnished room's wall: the furniture follows (or the reply names the piece
that could not fit). Headless: the eval's Stage-31 cases assert the typed openings after a real
build, the tag format on a side database, the palette table + CCLAYERSYNC re-sync, the balcony
notch/railing/EXT french-door host, and the edit_wall furniture re-home with a no-churn bed.

## Space-efficient layouts — corridor stub, auto-furnishing, foyer (Stage 30)

The field critique of Stage 29's output against the user's reference plan named four gaps, all
fixed in the engine:

- **The corridor is a STUB, not a band.** The full-width corridor burned ~11 m² (~15% of the
  floor). Now the master and the outermost bedroom run the full private depth to the spine wall,
  and circulation shrinks to a compact stub under the toilet column, fed from the dining hub
  through a cased opening — ~3 m² (~4%) on the sample 2BHK, the reclaimed area absorbed by the
  bedrooms. The critique gained a **circulation-share** check (Warn > 12%, Fail > 18%) that
  would have flagged the old output.
- **Plans come FURNISHED.** The solver runs every room through the Stage-10 furnishing engine
  (`FurnishingSolver` — pure, door swings baked as keep-out rects): beds + wardrobes + bedside
  tables, sofa/TV/coffee table, dining set, the kitchen counter run with sink/hob/fridge, WC
  fixtures — all staged as reviewable furniture ghosts and built with `RoomId` ownership so
  furnish_room/delete flows treat them like CCFURNISH output. Pieces that don't fit are skipped
  with an honest note, never overlapped. `ClearanceCheck` learned **companion pairs** (a chair
  tucks under its table, the bedside touches the bed, the counter run tiles, the wardrobe fronts
  the bed across the dressing gap) so furnished plans aren't spammed with CLR-03 noise while a
  real walking-gap violation (sofa 400 mm from the dining table) still fires.
- **The entrance is a foyer.** New catalog pieces `shoe-rack` and `showcase` land beside the
  entrance door against its wall, beyond the swing — and the entry room's furnishing respects
  them.
- **Balcony standard, corner-hinged doors.** 2BHK+ briefs get the balcony by default
  (`no-balcony` opts out); it fronts the plan and the entrance hops to the side wall by the
  foyer. Interior doors hinge near corners (jamb-safe, hosting-safe) so furniture walls stay
  unbroken — the reference plan's pattern.

Non-goals honoured: same residential scope as Stage 29; utility/balcony/corridor stay
unfurnished (no templates — honest note); no multi-storey change.

Test: `CCLAYOUTTEST` → the staged 2BHK now shows the stub corridor (~3 m²), full-depth
bedrooms, furniture ghosts in every room and the shoe rack beside the side entrance;
`CCINGESTBUILD` → `CCCRITIQUE` reads PASS with circulation share within bounds. Headless: the
eval's new `layout:`/`clearance:`/`critique:` cases assert the ≤8% share, full-depth bedrooms,
balcony default + opt-out, the side entrance with the dining window kept, every furniture role
resolving and sitting inside its room, corner-hinged doors, companion exemptions vs a real
violation, and the corridor-heavy Warn.

## Sheet-set export — publish to print (field ask)

*"Export this / prepare the sheet"* now has a deterministic answer (`SheetSet.cs`,
`CCSHEETS` / `export_sheets`): Glenley creates a **new dwg** beside the drawing —
`<drawing>-sheets.dwg` unless named — containing the whole documentation set, and leaves the
drawing untouched.

- **Cover sheet** (`A-001`): project title, client line, and the **sheet index** table.
- **Plan sheets** (`A-101`…): one per manifest floor (or one for a plain drawing). The plan
  arrives by **XREF at its manifest insert** — the sheets always show the saved state of the
  real drawing, never a diverging copy — through a **locked viewport** on a non-plottable layer,
  zoomed to the plan extents at the largest **standard scale** that fits (1:20 … 1:1000, or a
  fixed `scale:` override). The chosen scale is printed in the title block.
- **Schedules sheet** (`A-601`): the same deterministic `Schedules` tallies CCSCHED draws —
  door / window / stair, plus a **room schedule** (name, type, area m²) — rendered as tables in
  paper space, aggregated across every floor file.
- **Generic title block** on every sheet (A1 default, A2/A3 too, landscape): heavy frame,
  PROJECT / CLIENT / SHEET TITLE / SCALE / DATE / DRAWN BY / CHECKED BY / SHEET NO cells. Grey
  captions are fixed; every **value is its own editable TEXT placeholder** — pass
  `project:`/`client:`/`drawn_by:` to the tool, or double-click the text on the sheet. Page
  setup is pre-pointed at `DWG To PDF.pc3` with the matching ISO media, so each layout plots in
  one click.
- **Fail closed, never clobber**: an unsaved drawing refuses (the xref needs a .dwg on disk);
  an empty drawing refuses ("nothing to publish"); an existing file at the target is REPLACED
  only when it carries the engine's NOD stamp (`CARSON_SHEETSET`) — anyone else's dwg is
  refused with the fix. The report's counts (layouts, viewports, tables, xrefs) come from
  **re-opening the saved file**, never from intent.

Test: draw a small plan (walls + a door + a window + rooms), save, `CCSHEETS` → the report
names 3 sheets; open `<drawing>-sheets.dwg` → cover with index, the plan framed at a standard
scale, schedules filled, every title-block value editable. In the palette: *"export this for
print, project Villa Sharma, A3"* → `export_sheets` runs and the file opens in a background
tab. Headless: the eval's `sheets:` cases build a 9×6 m two-room shell in a side database,
export it, **re-open the result** and assert 3 layouts + the locked 1:20 viewport + 5 tables +
the xref + the stamp, then prove the three refusals (foreign file, bad paper, unsaved/empty)
teach their fixes.

## Reactive walls

The **centerline polyline is the editable master** (on the `CENTERLINE` layer, carrying
`CARSON_WALL` AXIS XData: id, role, width, flags). The visible **double-line faces are derived**
— regenerated from all masters by healing: same-role walls are boolean-unioned (L/T/cross corners
merge cleanly), the exterior shell is subtracted from interior partitions, and every column is
subtracted so walls read cleanly around them. The union is exploded into plain face *lines*
(tagged FACE) on the role layer.

A **reactor** (`WallReactor`) listens to the active database's `ObjectModified`/`ObjectErased`
events; when one of *our* objects (anything with `CARSON_WALL` XData) is moved/stretched/erased it
coalesces the change to the next `Application.Idle` and re-heals — with a re-entrancy guard so its
own regeneration never re-triggers it, and an XData check so foreign entities are never touched.
A wall/column is fully reconstructable from its master entity alone (geometry + XData).

## Layout

```
carson_2/
├─ CarsonCore.sln
├─ README.md
├─ load/                       # build output is copied here for NETLOAD (git-ignored)
│  └─ CarsonCore.dll
└─ src/CarsonCore/
   ├─ CarsonCore.csproj
   ├─ CarsonCommands.cs        # IExtensionApplication + CCPING + CCTESTLAYERS
   ├─ Config.cs                # units, wall presets, scales
   ├─ LayerStandards.cs        # layer → ACI + linetype; non-clobbering EnsureLayer
   ├─ Txn.cs                   # transaction + model-space append helpers
   ├─ GeometryUtils.cs         # offset / intersection / miter / polyline helpers
   ├─ WallXData.cs             # XData schema: axis / face / column (read/write)
   ├─ WallBuilder.cs           # offset/outline math + axis-master creation
   ├─ WallHealer.cs            # regenerate faces (region union/subtract + explode)
   ├─ WallReactor.cs           # auto-heal reactor (modified/erased + Idle, guarded)
   ├─ WallCommands.cs          # CCWALL / CCWALLINFO / CCWALLHEAL / CCWALLEXPLODE
   ├─ Columns.cs               # CCCOL + column XData
   ├─ Grid.cs                  # CCGRID
   ├─ IObjectType.cs           # IObjectType + TypeCatalog (door/window/stair/component types)
   ├─ Components.cs            # IComponentType + footprint/hint + ComponentPen + ProceduralComponent
   ├─ ComponentCatalog.cs      # procedural furniture/fixture library (registrations)
   ├─ ComponentData.cs         # ComponentRecord + CARSON_COMPONENTS store
   ├─ ComponentBuilder.cs      # draw/erase/regenerate a placed component
   ├─ PresetBackend.cs         # PresetBlockType (+RotDeg facing fix) + import/measure + persist + role routing + PresetLibrary (remembered library, auto-import)
   ├─ PresetAutoRouter.cs      # name-based library auto-classifier + batch import
   ├─ ComponentPreview.cs      # PreviewPen + GDI plan-preview for the component editor
   ├─ ComponentCommands.cs     # CCPLACE / CCPRESETIMPORT / CCLIBIMPORT / CCPRESETROT / CCCOMPONENTS / swap
   ├─ RoomData.cs              # RoomRecord + CARSON_ROOMS store + polygon math
   ├─ RoomBuilder.cs           # boundary trace + draw + boundary doors + reactive refresh
   ├─ RoomDetect.cs            # field fix — rooms from the wall-graph loops (view-independent) + CCDETECTROOMS
   ├─ RoomTaxonomy.cs          # building→room-type taxonomy + common spaces (Stage 10)
   ├─ FurnishingTemplates.cs   # per-room-type component + placement-rule recipes (Stage 10)
   ├─ RoomCommands.cs          # CCROOM / CCAREA / CCROOMTYPE / CCTEMPLATE
   ├─ FurnishGeometry.cs       # pure Vec2 + Geo2 (SAT overlap, containment) — standalone-testable
   ├─ FurnishingSolver.cs      # deterministic place/anti-collision solver (pure)
   ├─ FurnishCommands.cs       # CCFURNISH: obstacles + solve + transient ghost + commit + tile
   ├─ BuildingModel.cs         # Levels + CARSON_BUILDING store + plan↔building transforms (12A)
   ├─ BuildingCommands.cs      # CCLEVEL / CCBUILDING / CCBUILDINGINFO
   ├─ StructuralCommands.cs    # CCBEAM / CCSLAB / CCPLINTH / CCPARAPET / CCSTRUCTINFO (12B)
   ├─ SectionData.cs           # SectionView + CARSON_SECTIONS store + content hash (12C)
   ├─ SectionGenerator.cs      # one cut -> stacked multi-floor section (12C)
   ├─ SectionCommands.cs       # CCSECTION / CCELEVATION / CCSECTIONUPDATE (12C/12E/12F)
   ├─ ProjectModel.cs          # manifest (JSON + NOD mirror) + xref/side-load seams + file-aware levels (13)
   ├─ ProjectCommands.cs       # CCPROJECT / CCFLOOR / CCXCOMP / CCSYNC / CCWATCH (13)
   ├─ ProjectWatcher.cs        # auto-save floor tabs + auto-reload changed xrefs + auto-regen (13)
   ├─ SheetSet.cs              # field ask — plot-ready sheet set (cover/plans/schedules) into a new dwg + CCSHEETS
   ├─ Ingest/                  # Stage 21 — ingestion foundation (plan-ingestion.md §1–§2)
   │  ├─ Calibration.cs        # mm-per-source-unit + NOD persistence + distance/feet-inches parsing
   │  ├─ CandidateModel.cs     # SourceShape snapshots + Candidate staging model + session
   │  ├─ IngestClassifier.cs   # pluggable layer⊕shape⊕text heuristics + AI-assist hook
   │  ├─ IngestOverlay.cs      # transient ghost overlay (confidence labels, review colors)
   │  ├─ IngestBuilder.cs      # accepted candidates -> CC objects + heal + Stage-9 + verify
   │  ├─ IngestCommands.cs     # CCCALIBRATE / CCINGEST* commands + the sample feed
   │  ├─ SingleLine.cs         # Stage 22 — centerline network -> walls/rooms/openings + dim verify
   │  ├─ SingleLineCommands.cs # Stage 22 — CCTRACE / CCFROMSINGLELINE / CCTRACETEST
   │  ├─ ImagePlan.cs          # Stage 23 — vision JSON parse + px->mm map (+dim remap) + room-box wall drafting + AI point candidates
   │  ├─ ImageCommands.cs      # Stage 23 — CCFROMIMAGE (underlay + median calibrate + rectify) / CCIMAGETEST
   │  ├─ PlanRectify.cs        # Stage 23 — printed dimensions reshape wobbly geometry onto a rectilinear grid
   │  ├─ DoorSwing.cs          # doors open INTO a room, hinge by the nearest wall (AI/arc hint disambiguates)
   │  ├─ CenterlineNet.cs      # Stage 22/24 — shared graph: split/snap, gap bridging, faces, chains
   │  ├─ Adopt.cs              # Stage 24 — AdoptPlanRule (merge/re-role/rooms) + dedupe + sample
   │  └─ AdoptCommands.cs      # Stage 24 — CCADOPT / CCADOPTTEST
   └─ Ai/                      # Stage 14 — the AI shell (ai-controller.md §1/§9)
      ├─ LlmAuth.cs            # provider toggle (subscription/API), OAuth token refresh
      ├─ LlmClient.cs          # streamed /v1/messages + prompt caching + token accounting
      ├─ AgentPalette.cs       # PaletteSet + WebView2 + JS<->C# bridge
      ├─ chat.html             # embedded monochrome chat UI
      ├─ DrawingSummary.cs     # live "what's in this drawing" context block
      ├─ MainThread.cs         # background->AutoCAD-main-thread marshal
      ├─ AgentCommands.cs      # CCAGENT, CCADMIN (bridges the plugin's Google session into the admin dashboard), CCUPDATE
      ├─ UpdateChecker.cs      # self-serve updates — gateway feed check + sha256-verified bundle swap
      ├─ BuildingIndex.cs      # Stage 15 — cross-file object index + local embeddings + query API
      ├─ IndexTracker.cs       # Stage 15 — dirty-marking reactor (add/move/edit/delete)
      ├─ IndexCommands.cs      # Stage 15 — CCINDEX / CCINDEXQ
      ├─ FloorReader.cs        # Stage 16A — side-load a floor's DWG -> in-memory FloorModel + summary
      ├─ TargetFinder.cs       # Stage 16B — intent parse + wall-graph corners/junctions -> ResolvedIntent
      ├─ FinderCommands.cs     # Stage 16 — CCFLOORREAD / CCFIND / CCFINDCLEAR + transient dry-run markers
      ├─ ToolRegistry.cs       # Stage 17 — CC commands as typed LLM tools (wrap engines, no free-draw)
      ├─ Executor.cs           # Stage 17 — agentic loop: execute tool_use, SafeExecute, self-test gate
      ├─ LspScript.cs          # Stage 18 — canonical .lsp export (id-tagged entmake blocks + provenance)
      ├─ LspEditor.cs          # Stage 18 — SEARCH/REPLACE atomic editor + dialect parser + idempotent reload
      ├─ LspCommands.cs        # Stage 18 — CCLSP
      ├─ Mentions.cs           # Stage 19a — @floor/@room/@component/@view/@handle context attach
      ├─ ProjectRules.cs       # Stage 19b — .carsonrules system-context injection + CCRULES
      ├─ Retrieval.cs          # Stage 19c — budgeted index retrieval (RAG) per turn
      ├─ Checkpoints.cs        # Stage 19e — pre-edit project snapshots + CCRESTORE/CCCHECKPOINT
      ├─ PickCommands.cs       # 19 UX — CCPICKPT/CCPICKRECT/CCPICKSEL (coords → chat input)
      ├─ EvalHarness.cs        # Stage 20/21 — CCEVAL suite (guardrails + resolver + ingest evals)
      ├─ ArchitectBrain.cs     # Stage 25 — brain toggle + architect persona + rules KB + CCBRAINKB
      ├─ architect-rules.json  # Stage 25 — the shipped rules KB (embedded; override via CCBRAINKB)
      ├─ Circulation.cs        # Stage 26 — room/door connectivity graph + checks + CCCIRC/CCCIRCTEST
      ├─ Placement.cs          # Stage 27 — placement scoring, adjacency + clearance checks, CCDESIGNCHECK/CCPLACETEST
      ├─ Advisor.cs            # Stage 28 — advisory brief + proposal session + confirm-gated place, CCPROPOSE*
      ├─ ResidentialProgram.cs # Stage 29/30 — brief → room program (authored standards table)
      ├─ LayoutSolver.cs       # Stage 29/30 — zoned solver: corridor stub, furnishing, foyer + CCLAYOUTTEST
      └─ PlanCritique.cs       # Stage 29/30 — scored critique (grid/proportion/daylight/plumbing/zoning/circulation-share) + CCCRITIQUE
    eval/
      └─ run-eval.ps1          # Stage 20 — headless accoreconsole runner (exit 0 = green)
```

## Build

> **Close AutoCAD before building.** Once you have NETLOADed `CarsonCore.dll`, AutoCAD holds
> a lock on it. A rebuild while AutoCAD is open cannot overwrite the loaded copy — the build
> still succeeds, but the post-build copy to `load/` is **skipped with a warning** instead of
> failing. Close AutoCAD (or restart it) to pick up a fresh build.

Use the Visual Studio 2022 MSBuild (it has the .NET Framework 4.8 targeting pack):

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    CarsonCore.sln -p:Configuration=Release -p:Platform=x64
```

The compiled DLL lands in `src\CarsonCore\bin\x64\Release\CarsonCore.dll` and is copied to
`load\CarsonCore.dll`.

## Load & run in AutoCAD

1. Start **AutoCAD 2024** and open (or create) any drawing.
2. Type `NETLOAD` at the command line and press Enter.
3. In the file dialog, browse to **`load\CarsonCore.dll`** and click **Open**.
   - You should see `Glenley Core loaded` printed to the command line.
4. Type `CCPING` and press Enter.
   - You should see `Glenley Core alive`.

> **Tip:** If `NETLOAD` is blocked by security settings, set the system variable
> `SECURELOAD` to `0` (or add the `load\` folder to the **Trusted Locations** via the
> `TRUSTEDPATHS` variable / *Options → Files → Trusted Locations*), then retry.

## Not yet implemented

The stage maps in `ai-controller.md` (§1–§10, Stages 13–20) and `plan-ingestion.md` (Stages
21–24) are complete. What a plan brings — CC-native drawing, a single-line sketch, a photo, or
a vanilla DWG — Glenley can now read, stage, confirm and build.

Phase 6 (`architect-brain.md`, Stages 25–28) is complete: the brain toggle + persona + editable
rules KB, the circulation/connectivity and placement/adjacency/clearance analysis engines, and
the advisory loop with confirm-gated propose-and-place. The Architect Brain recommends with
cited rules and measured values, proposes as ghosts, and builds only what the user explicitly
picks.
