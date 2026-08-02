#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CarsonCore
{
    /// <summary>
    /// Stage 17 — the CC commands exposed to the LLM as typed tools (ai-controller.md §5,
    /// TOOL-CALL path). Every tool WRAPS a deterministic Glenley engine (the same code the
    /// interactive commands run after their prompts) — there is NO new geometry logic here, and
    /// no tool exists that free-draws raw entities. That is the guardrail: the model can only
    /// compose the vocabulary below.
    ///
    /// Coordinates are millimetres in HOST display coordinates. Tools that draw plan content
    /// (walls, openings, rooms, furnishing) hit-test the point against the floor xrefs and route
    /// the edit into the floor FILE exactly like the interactive commands do (Stage 13), so the
    /// executor works on the project structure transparently.
    ///
    /// Execution context: <see cref="Executor"/> calls <see cref="Execute"/> on the AutoCAD main
    /// thread (MainThread.Invoke) and converts any exception into an "error: …" result — except
    /// tools flagged <see cref="OffMainThread"/>, which run on the executor's background thread
    /// and hop to the main thread themselves per db phase (their remote step takes minutes).
    /// </summary>
    internal static class ToolRegistry
    {
        /// <summary>Tools that never change the drawing — excluded from the executor's
        /// changed-something self-test. Everything else is mutating.</summary>
        private static readonly HashSet<string> NonMutating = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "read_drawing", "resolve_target", "analyze_circulation", "check_adjacency",
            "check_clearances", "score_placement", "propose_placements", "update_views",
            "read_lsp_script", "read_lsp_region",
            // Pure UI — nothing in the drawing. Classified mutating, ask_user was (a) BLOCKED by
            // the executor's clarify gate with an error telling the model to "ask the user to
            // choose" (the exact thing it was doing), (b) checkpointed for no reason, and (c)
            // flagged by the self-test as "drawing unchanged — handed back for diagnosis" on
            // every legitimate question (recurring field noise).
            "ask_user",
            // Session-only: they edit the STAGED candidate model + its ghost overlay, never the
            // drawing database — only ingest_build materializes anything.
            "ingest_review", "ingest_stage",
            // Stage 29: generate_layout only STAGES its solved plan (same session/overlay as
            // ingest_stage); critique_plan is pure analysis over the floor reader.
            "generate_layout", "critique_plan",
        };

        internal static bool IsMutating(string name) => !NonMutating.Contains(name);

        /// <summary>Mutating tools whose SUCCESS legitimately may change nothing countable in the
        /// drawing: they stage candidates for review (a re-run even reuses its underlay). The
        /// executor's self-test ("drawing unchanged = request unfulfilled") would cry wolf on
        /// them — in the field it flagged a perfectly good re-staging pass as a failure.</summary>
        private static readonly HashSet<string> StagingTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ingest_image_plan",
            // export_sheets writes a NEW dwg beside the drawing and leaves the drawing itself
            // untouched — its success never moves a count in the self-test's metrics.
            "export_sheets",
        };

        internal static bool StagesOnly(string name) => StagingTools.Contains(name);

        /// <summary>Tools with a LONG REMOTE step (an LLM call measured in minutes) that manage
        /// their own main-thread hops for the db-touching phases. The executor runs these on its
        /// background thread instead of inside one blanket MainThread.Invoke — a minutes-long job
        /// on the main thread freezes AutoCAD, exceeds the invoke's completion wait, and the
        /// abandoned job then starves every later invoke (field failure: three ingest_image_plan
        /// calls in a row died with "MainThread.Invoke timed out").</summary>
        private static readonly HashSet<string> OffMain = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ingest_image_plan",
        };

        internal static bool OffMainThread(string name) => OffMain.Contains(name);

        // ---- definitions (Anthropic tool schema) ----

        internal static JsonArray Definitions()
        {
            return new JsonArray
            {
                Def("read_drawing",
                    "Read the current state: project manifest, levels, object counts, and — when 'floor' is given " +
                    "(index, 'ground', 'L2', a level name or file fragment) — that floor's REAL contents read through " +
                    "the xref (walls with centerlines, rooms, openings, stairs, columns). Use this to verify what " +
                    "exists before and after acting.",
                    Props(("floor", "string", "Optional floor spec; omit for the host/project overview only."))),

                Def("analyze_circulation",
                    "Run the deterministic circulation/connectivity analysis (Stage 26): builds the room/door " +
                    "graph of a floor (entrance, rooms, corridors, stair as nodes; doors as edges) and reports, " +
                    "with measured mm values and KB rule citations — per-room reachability from the entrance, the " +
                    "narrowest width along each best route, room-through-room routing (en-suite excepted), " +
                    "dead-end corridors, corridor/door widths vs the KB minimums, and stair reachability (all " +
                    "floors when 'floor' is omitted, including the vertical-link summary). READ-ONLY — nothing " +
                    "changes; failing rooms/doors are ghost-highlighted transiently. Use this for any 'is X " +
                    "reachable / wide enough / a good route' question instead of estimating from coordinates, " +
                    "and quote its numbers and rule ids in your answer.",
                    Props(("floor", "string", "Optional floor spec (index, 'ground', 'L2', a level/file name); " +
                                              "omit to analyze every floor plus the vertical stair link."))),

                Def("check_adjacency",
                    "Check the plan's room adjacencies against the KB's desired-adjacency matrix for a building " +
                    "type (Stage 27): 'near' pairs (kitchen near dining) verified by shared walls / connecting " +
                    "doors, 'no-door' pairs (a toilet must not open into the kitchen) verified against the real " +
                    "door topology. READ-ONLY; returns satisfied/violated per pair with KB rule citations. Use " +
                    "for 'is the layout sensible / can the toilet open there' questions and quote its findings.",
                    Props(("floor", "string", "Optional floor spec; omit to check every floor."),
                          ("building", "string", "Building type key (residential, hotel, office, …); " +
                                                 "default residential."))),

                Def("check_clearances",
                    "Run the deterministic clearance/offset checks (Stage 27): door swings (a door that cannot " +
                    "open 90° on any hinge/side), sliver wall offsets, plot setbacks when a site boundary " +
                    "polyline exists (SITE/BOUNDARY layer), and furniture gaps from real catalog footprints — " +
                    "each against the KB minimums, with measured mm values and rule citations. READ-ONLY; " +
                    "failing spots are ghost-highlighted transiently.",
                    Props(("floor", "string", "Optional floor spec; omit to check every floor."))),

                Def("score_placement",
                    "Score candidate locations for an element (stair, room, column, …) against the KB rules " +
                    "(Stage 27): reachability of the containing room, centrality to the circulation core, " +
                    "footprint fit + wall clearance, not blocking doors/windows, column-grid alignment, and " +
                    "vertical stacking over other floors' stairs — returning a ranked list with the per-aspect " +
                    "breakdown and measured values so you can explain WHY one spot beats another. Pass points " +
                    "to score specific spots, or OMIT points to auto-generate ranked candidates from the plan's " +
                    "public rooms. READ-ONLY — analysis only, nothing is placed; candidates are ghost-" +
                    "highlighted. Quote the breakdown lines (they already cite the rules) in your answer.",
                    PropsWithPoints("points",
                        "Optional candidate points [[x,y],…] (host mm); omit to auto-generate candidates.",
                        ("element", "string", "What is being placed: stair (default), room, column, …"),
                        ("floor", "string", "Optional floor spec; default: the first/only floor."),
                        ("width", "number", "Footprint width in mm; default 1000 (stair)."),
                        ("depth", "number", "Footprint depth in mm; default 2000 (stair)."))),

                Def("propose_placements",
                    "PROPOSE ranked placements for an element (stair, column) as DRY-RUN GHOSTS (Stage 28): " +
                    "scores candidates (auto-generated from the plan's public rooms, or the points you pass), " +
                    "ghost-highlights each footprint in the drawing, stores the proposal session and returns the " +
                    "advisory brief — recommendation + per-aspect why (rules cited, values measured) + pros/cons " +
                    "+ alternatives. NOTHING IS BUILT. Present the options to the user and STOP — the user picks; " +
                    "only then place_proposal builds their pick. Never treat a proposal as consent.",
                    PropsWithPoints("points",
                        "Optional candidate points [[x,y],…] (host mm); omit to auto-generate candidates.",
                        ("element", "string", "stair (default) or column."),
                        ("floor", "string", "Optional floor spec; default: the first/only floor."),
                        ("width", "number", "Footprint width in mm; default 1000 (stair)."),
                        ("depth", "number", "Footprint depth in mm; default 2000 (stair)."))),

                Def("place_proposal",
                    "Place ONE option from the current placement proposal through the deterministic engine " +
                    "(stair/column), at the proposal's exact stored coordinates — the confirm-gated 'act' step " +
                    "of the advisory loop. Call ONLY after the user explicitly picked an option in chat and " +
                    "approved building it, then pass confirm=true. The turn's checkpoint covers the change " +
                    "(RESTORE undoes it); the session closes on success.",
                    Props(("option", "number", "The option number the USER picked (1..N from the proposal)."),
                          ("confirm", "boolean", "Must be true, and only after the user's explicit pick + approval.")),
                    "option", "confirm"),

                Def("resolve_target",
                    "Run Glenley's deterministic target finder on a natural-language request (e.g. 'every junction and " +
                    "corner of the ground floor', 'the staircase on L1'). Returns real counts, locations (host mm) and " +
                    "a proposed path as a ResolvedIntent JSON, and highlights the points in the drawing. Use it to get " +
                    "exact target points before executing; never invent coordinates the resolver can give you.",
                    Props(("request", "string", "The request to resolve, in plain words.")),
                    "request"),

                Def("draw_wall",
                    "Draw one wall from a centerline point path. The centerline is the editable master; clean double-" +
                    "line faces are generated by the healer. Points over a floor xref auto-route the wall into that " +
                    "floor's file.",
                    PropsWithPoints("points", "Centerline points [[x,y],[x,y],…], at least two.",
                        ("width", "number", "Wall width in mm; default 200 exterior / 150 interior."),
                        ("role", "string", "'exterior' (default) or 'interior'."),
                        ("hatch", "boolean", "Poché the wall faces; default false.")),
                    "points"),

                Def("edit_wall",
                    "Move, extend, shorten or reshape an EXISTING wall by replacing its centerline outright — " +
                    "the deterministic alternative to the LISP-editorial path for 'shift/extend/shorten this " +
                    "wall'. Pass at:[[x,y]] (one point on or near the wall's CURRENT centerline — from " +
                    "resolve_target or read_drawing) to identify which wall, and points:[[x,y],…] for its NEW " +
                    "centerline (same convention as draw_wall: the whole centerline, not a delta/offset). " +
                    "Openings already hosted on the wall stay at the same distance-along and re-home onto the " +
                    "new geometry automatically; the wall (and any room whose boundary depends on it) heals/" +
                    "re-traces once afterward. Points over a floor xref route the edit into that floor's file. " +
                    "Never fall back to reading/editing the canonical .lsp for a plain wall move — this tool " +
                    "IS the direct engine path.",
                    AddPointsProp(
                        PropsWithPoints("points", "The wall's NEW centerline [[x,y],[x,y],…], at least two points.",
                            ("width", "number", "Optional: also change the wall's width in mm.")),
                        "at", "One point on/near the wall's CURRENT centerline, identifying which wall to edit."),
                    "at", "points"),

                Def("create_column_layout",
                    "Place one or many structural columns, one at each [x,y] point (e.g. the corner/junction points " +
                    "from resolve_target). Columns get XData, land on the COLS layer and the walls heal around them " +
                    "(de-clash) automatically. Points over a floor xref route the columns into that floor's file. " +
                    "By default an existing column already sitting at a point is REPLACED (so re-running with new " +
                    "width/poche upgrades in place, never stacks duplicates); pass replace=false to stack anyway.",
                    PropsWithPoints("points", "Column centre points [[x,y],…].",
                        ("width", "number", "Column width/diameter in mm; default from Config."),
                        ("depth", "number", "Column depth in mm; default = width."),
                        ("round", "boolean", "Round instead of rectangular; default false."),
                        ("poche", "boolean", "Solid poché fill; default TRUE (structural columns read solid in plan)."),
                        ("replace", "boolean", "Replace any existing column at each point; default true.")),
                    "points"),

                Def("delete_columns",
                    "Delete the column nearest each [x,y] point (within tolerance), including its poché fill; the " +
                    "walls heal back. Searches the host drawing AND the floor file under each point. Use with " +
                    "coordinates from resolve_target or read_drawing.",
                    PropsWithPoints("points", "Points at/near the columns to delete [[x,y],…].",
                        ("tolerance", "number", "Search radius in mm around each point; default 600.")),
                    "points"),

                Def("delete_objects",
                    "Delete Glenley objects near each [x,y] point: stairs (block + record + schedules), components/" +
                    "furniture, beams/slabs/plinths/parapets, columns, walls, or AI-editorial geometry (deleting one " +
                    "entity of an editorial region removes the WHOLE region). Searches the host drawing AND the " +
                    "floor file under each point; walls re-heal. This is the tool for 'remove that stair / that " +
                    "furniture / that hatch / that wall / the schedule tables / the edited geometry' — never try to " +
                    "empty a .lsp region instead, and never edit_wall a wall down to nothing to fake a delete.",
                    PropsWithPoints("points", "Points at/near the objects to delete [[x,y],…] — for wall, a point " +
                        "near its CENTERLINE (from read_drawing/resolve_target). Required for every kind except " +
                        "schedule (the schedule stack is one object at one anchor — no points needed).",
                        ("kind", "string", "Restrict what may be deleted: stair, component (alias: furniture, " +
                            "fixture), column, beam, slab, plinth, parapet, section (alias: view, elevation — one " +
                            "entity of a stored view takes the WHOLE view + its record; use for a view misplaced " +
                            "into a floor file), editorial, hatch (a hatch fill near the point), room (the room " +
                            "definition + label + floor tile; walls and furniture stay), wall (the single wall " +
                            "NEAREST each point — its centerline master; the derived double-line faces and any " +
                            "hosted doors/windows go with it, and the result names every deleted wall; " +
                            "MUST be named explicitly, never implied by 'any'), schedule (alias: table — the whole " +
                            "CCSCHED table stack; deletion also stops its auto-refresh so it stays gone), plain " +
                            "(alias: sketch, line — hand-drawn untagged geometry; NEVER fake-delete by collapsing " +
                            ".lsp regions), or any (default — hatch, room, wall, schedule and plain only match " +
                            "when named explicitly)."),
                        ("tolerance", "number", "Search radius in mm around each point; default 1000."))),

                Def("draw_grid",
                    "Draw a structural grid (numbered vertical + lettered horizontal lines with bubbles). PREFER " +
                    "explicit positions: xs = the X of every vertical line, ys = the Y of every horizontal line " +
                    "(host mm) — real bays are rarely uniform, so put the lines exactly ON the column coordinates " +
                    "from resolve_target. Alternatively pass a uniform grid (origin + cols/col_spacing/rows/" +
                    "row_spacing). Drawn over a floor xref, the grid routes into that floor's file.",
                    PropsWith2Arrays(
                        ("xs", "X coordinates (mm) of the vertical grid lines, left to right."),
                        ("ys", "Y coordinates (mm) of the horizontal grid lines, bottom to top."),
                        ("origin_x", "number", "Uniform mode: grid origin X in mm."),
                        ("origin_y", "number", "Uniform mode: grid origin Y in mm."),
                        ("cols", "integer", "Uniform mode: number of vertical grid lines."),
                        ("col_spacing", "number", "Uniform mode: spacing between vertical lines in mm."),
                        ("rows", "integer", "Uniform mode: number of horizontal grid lines."),
                        ("row_spacing", "number", "Uniform mode: spacing between horizontal lines in mm."))),

                Def("delete_grid",
                    "Delete structural grid lines/bubbles (AXIS layer) lying fully inside the window (x1,y1)-" +
                    "(x2,y2) — searches the host drawing and the floor file under the window. To remove one wrong " +
                    "vertical line, use a thin tall window around its X that also covers its number bubble below " +
                    "the plan; a window around everything clears the whole grid.",
                    Props(("x1", "number", "Window corner X."),
                          ("y1", "number", "Window corner Y."),
                          ("x2", "number", "Opposite corner X."),
                          ("y2", "number", "Opposite corner Y.")),
                    "x1", "y1", "x2", "y2"),

                Def("draw_section",
                    "Generate a full-height LIVE building section from a cut line across a plan: walls/columns poché, " +
                    "beams, slab bands, stairs, openings, plinth/parapet across all levels. The view auto-updates when " +
                    "the model changes. Use the exact cut-line endpoints from resolve_target when cutting through a " +
                    "named target.",
                    Props(("x1", "number", "Cut line start X (in a reference plan)."),
                          ("y1", "number", "Cut line start Y."),
                          ("x2", "number", "Cut line end X."),
                          ("y2", "number", "Cut line end Y."),
                          ("view_direction", "string", "Which way the section looks: North, South (default), East or West."),
                          ("place_x", "number", "Optional view placement X; omitted = auto-placed clear of the plans."),
                          ("place_y", "number", "Optional view placement Y.")),
                    "x1", "y1", "x2", "y2"),

                Def("draw_elevation",
                    "Generate a LIVE elevation of one building face (storey outlines, openings at true heights, " +
                    "chajjas, grid bubbles, level ladder). The view line is computed automatically just outside the " +
                    "chosen face.",
                    Props(("face", "string", "Which face: North, South, East or West."),
                          ("inside_x", "number", "Optional X of a point INSIDE the plan to elevate (picks the building when several); omitted = plan centre."),
                          ("inside_y", "number", "Optional Y of that inside point."),
                          ("place_x", "number", "Optional view placement X; omitted = auto-placed clear of the plans."),
                          ("place_y", "number", "Optional view placement Y.")),
                    "face"),

                Def("add_door",
                    "Place a door on the wall nearest [x,y] (the point must be on/near a CC wall; over a floor xref " +
                    "it routes into the floor file). The wall break and swing symbol are generated by the healer.",
                    Props(("x", "number", "Point on the host wall, X."),
                          ("y", "number", "Point on the host wall, Y."),
                          ("width", "number", "Opening width in mm; default from Config."),
                          ("type", "string", "Door type key from the catalog; default the standard type.")),
                    "x", "y"),

                Def("add_window",
                    "Place a window on the wall nearest [x,y] — same behaviour as add_door.",
                    Props(("x", "number", "Point on the host wall, X."),
                          ("y", "number", "Point on the host wall, Y."),
                          ("width", "number", "Opening width in mm; default from Config."),
                          ("type", "string", "Window type key from the catalog; default the standard type.")),
                    "x", "y"),

                Def("swap_opening",
                    "Change the door/window nearest [x,y]: type and/or width and/or flip the hand/swing. The wall " +
                    "re-heals automatically.",
                    Props(("x", "number", "Point near the opening, X."),
                          ("y", "number", "Point near the opening, Y."),
                          ("type", "string", "New type key (optional)."),
                          ("width", "number", "New width in mm (optional)."),
                          ("flip", "boolean", "Cycle the hand/swing side (optional).")),
                    "x", "y"),

                Def("delete_opening",
                    "Delete the door/window nearest [x,y]; the wall heals closed.",
                    Props(("x", "number", "Point near the opening, X."),
                          ("y", "number", "Point near the opening, Y.")),
                    "x", "y"),

                // NOTE for draw_stair callers: the stair engine now validates the SITE — the body
                // (walk path ± width/2) must stay clear of every wall face, inside the room it
                // starts in, and the first riser must be approachable. Impossible placements are
                // refused with the fix; plan the footprint against read_drawing's coordinates.
                Def("setup_project",
                    "Set up the PROJECT / FILE / FLOOR STRUCTURE before drawing a building (Stage 13, non-" +
                    "interactive): creates the project manifest, the stacked levels, ONE DWG FILE PER FLOOR " +
                    "and xrefs them side by side into this host drawing. Do this FIRST for any multi-storey " +
                    "design (or when the user names floors) — then draw each floor's plan over its xref spot " +
                    "and the drawing tools route the geometry into that floor's file automatically. Requires " +
                    "the host drawing to be SAVED (the files live next to it); idempotent — re-running adds " +
                    "only missing floors. A quick single-floor sketch in an unsaved drawing can skip this and " +
                    "draw in the host directly.",
                    Props(("project", "string", "Project name; default: the DWG file name."),
                          ("floors", "number", "Number of storeys (1..50); default 1."),
                          ("names", "string", "Optional comma-separated floor names ('Ground,First,Terrace'); " +
                                              "default Ground / Level N."),
                          ("height", "number", "Floor-to-floor height in mm; default from Config (3000)."),
                          ("base_x", "number", "X of floor 0's xref insert in the host; default 0."),
                          ("base_y", "number", "Y of the xref row; default 0."),
                          ("spacing", "number", "X gap between floor xrefs; default 40000."))),

                Def("detect_rooms",
                    "Create ROOMS from the walls already drawn: walks the CC wall centerline graph (view-" +
                    "independent, exact), finds every enclosed loop of 1.5 m2 or more that has no room yet, and " +
                    "creates each as a room record with boundary + area tag + its boundary doors. Corridor-shaped " +
                    "loops are typed 'corridor' (a stated default — retype if wrong); others get placeholder " +
                    "names to be set with create_room or by asking the user. Idempotent (existing rooms are " +
                    "skipped). ALWAYS call this after drawing a wall layout — rooms are what the circulation/" +
                    "adjacency analyses and furnishing read; never invent room corners yourself when the walls " +
                    "already enclose them.",
                    Props(("floor", "string", "Optional floor spec (index, 'ground', 'L2', file fragment); " +
                                              "omit for the active/host drawing."))),

                Def("create_room",
                    "Create a Room from the closed wall loop around the point [x,y]: walks the CC wall " +
                    "centerline graph (view-independent, exact) for the enclosing loop and records boundary " +
                    "doors. Over a floor xref the room is written into the floor file. If the walls don't " +
                    "close around the point, pass corners to define the boundary polygon explicitly.",
                    PropsWithPoints("corners",
                        "Optional explicit room boundary polygon [[x,y],…] in host coords — use when boundary " +
                        "tracing fails or the exact shape is known.",
                        ("x", "number", "A point INSIDE the room, X."),
                        ("y", "number", "A point INSIDE the room, Y."),
                        ("name", "string", "Room name (optional)."),
                        ("room_type", "string", "Room type key, e.g. bedroom, kitchen, toilet (optional).")),
                    "x", "y"),

                Def("tag_room_areas",
                    "Tag rooms with their name + area label. With [x,y]: tags the one room at that point. WITHOUT " +
                    "x/y: tags EVERY room in the project (host + all floor files) — use this for 'label the rooms'.",
                    Props(("x", "number", "Optional point inside one room, X."),
                          ("y", "number", "Optional point inside one room, Y."))),

                Def("furnish_room",
                    "Furnish the room at [x,y] from its type's template (deterministic solver: fits everything, " +
                    "avoids walls/columns/stairs/door swings; kitchen counters, beds, sofas, WC/basin/shower, floor " +
                    "tile). The room must exist (create_room). Re-furnishing a furnished room REPLACES its " +
                    "furniture in place — same template = little or no visible change, which is success. Use a " +
                    "different variant for a new arrangement, or delete_objects kind=furniture to clear first.",
                    Props(("x", "number", "A point inside the room, X."),
                          ("y", "number", "A point inside the room, Y."),
                          ("room_type", "string", "Assign/override the room type first (needed when the room has no templated type)."),
                          ("variant", "integer", "Arrangement variant 0-3; default 0.")),
                    "x", "y"),

                Def("draw_stair",
                    "Draw a staircase. DEFAULT SHAPE IS A FOLDED U (dog-leg switchback — the standard house " +
                    "stair). When the user gave NO location, OMIT corners entirely — the engine places the " +
                    "stair itself at the fixed default spot (a U whose first flight runs along an EXTERIOR " +
                    "wall) and reports where; NEVER invent corner coordinates. With a location: pass TWO " +
                    "corner points (the entry point and a point along the first flight's direction) and the " +
                    "engine builds the balanced U itself, folding to whichever side fits the room. SITE RULES " +
                    "are enforced by the engine, not optional: the body must stay inside its room, clear of " +
                    "every wall face, the entry approachable, and one long side must run along a wall (an " +
                    "EXTERIOR wall preferred) — impossible placements are refused with nothing drawn. " +
                    "Riser/tread solve from the floor height (2R+T rule); landings at turns; plan block + " +
                    "record + schedules update; the section system reads the same record. The result reports " +
                    "the profile (Flight -> Landing -> Flight) — check it matches the intent.",
                    PropsWithPoints("corners", "Corner points [[x,y],…]. OMIT when the user named no " +
                        "location (the engine picks the default exterior-wall spot). Two points = entry + " +
                        "first-flight direction (shaped per 'shape'); three or more = the explicit " +
                        "footprint-edge path with a corner at each turn (your geometry is used as given).",
                        ("shape", "string", "'U' (default — used whenever the user did NOT name a shape) or " +
                            "'straight'. Pass 'straight' ONLY when the user explicitly asked for a straight " +
                            "flight; for an L or custom shape pass 3+ corners instead."),
                        ("floor_height", "number", "Floor-to-floor height H in mm; default from Config."),
                        ("width", "number", "Stair width in mm; default 1000."),
                        ("side", "integer", "Which side of the corner path the body extends: 1 or -1. OMIT for " +
                            "AUTO (recommended) — the body extends away from the wall nearest the first corner, " +
                            "so the stair stays inside the stairwell."))),

                Def("draw_beam",
                    "Draw a beam along a path with level + width/depth XData so sections derive its true elevation.",
                    PropsWithPoints("points", "Beam path points [[x,y],…], at least two.",
                        ("level", "integer", "Building level index; default 0."),
                        ("width", "number", "Beam width in mm; default 230."),
                        ("depth", "number", "Beam depth in mm; default 450.")),
                    "points"),

                Def("draw_slab",
                    "Draw a floor slab boundary with level + thickness XData for the section system.",
                    PropsWithPoints("points", "Slab boundary points [[x,y],…], at least three.",
                        ("level", "integer", "Building level index; default 0."),
                        ("thickness", "number", "Slab thickness in mm; default from the level.")),
                    "points"),

                Def("hatch_area",
                    "Hatch a closed area on A-HATCH. A point inside a ROOM hatches the room's stored boundary " +
                    "(works on any floor, any zoom — use this for 'hatch the rooms'); corners hatch an explicit " +
                    "polygon; otherwise the boundary is traced around the point like CCHATCH. Routed into the " +
                    "floor file under the point/corners.",
                    PropsWithPoints("corners",
                        "Optional explicit boundary polygon [[x,y],…] in host coords (e.g. a stair landing or any " +
                        "region that isn't a room).",
                        ("x", "number", "A point inside the area, X."),
                        ("y", "number", "A point inside the area, Y."),
                        ("pattern", "string", "ANSI31 (default), SOLID, NET, CONCRETE, or any AutoCAD pattern name."),
                        ("scale", "number", "Hatch scale; default the annotation scale."),
                        ("color", "string", "Optional hatch colour: red, yellow, green, cyan, blue, magenta, " +
                            "white, gray, orange, or an ACI number 1-255; default ByLayer.")),
                    "x", "y"),

                Def("copy_objects",
                    "COPY part of the plan — the CC walls whose whole centerline sits inside the window, " +
                    "their doors/windows, rooms (records + tags) and furniture — to another floor FILE or " +
                    "another spot, WITHOUT redrawing. 'Move/shift the plan to the ground floor' = " +
                    "copy_objects with to:<floor>, then (only after the user's explicit go-ahead) " +
                    "delete_objects on the originals — NEVER re-generate a layout over a drawing that " +
                    "still holds content. Everything is reconstructed through the standard engines " +
                    "(healed walls, hosted openings, tagged rooms); this tool never deletes the source. " +
                    "Columns/stairs are counted in the reply, not copied — re-place them at the destination.",
                    PropsWithPoints("corners",
                        "The window's two OPPOSITE corners [[x0,y0],[x1,y1]] around the part to copy, host coords.",
                        ("to", "string", "Target floor (its name, file fragment, or 'L<n>'); omit or 'host' " +
                            "= copy within this drawing."),
                        ("dest_x", "number", "Host X where the window's MIN corner should land. Omit together " +
                            "with dest_y when copying to a floor file to keep the same display spot."),
                        ("dest_y", "number", "Host Y where the window's MIN corner should land.")),
                    "corners"),

                Def("place_component",
                    "Place one furniture/fixture component by role (e.g. bed-double, sofa, wc, basin, shower, car) " +
                    "at a point. Resolves learned preset blocks first, procedural geometry as fallback.",
                    Props(("role", "string", "Component role key."),
                          ("x", "number", "Insertion X."),
                          ("y", "number", "Insertion Y."),
                          ("rotation", "number", "Rotation in degrees; default 0.")),
                    "role", "x", "y"),

                Def("add_dimension",
                    "Add one aligned dimension between two points, dimension line through the location point (A-DIMS, " +
                    "whole-mm).",
                    Props(("x1", "number", "First extension point X."),
                          ("y1", "number", "First extension point Y."),
                          ("x2", "number", "Second extension point X."),
                          ("y2", "number", "Second extension point Y."),
                          ("loc_x", "number", "Dimension line location X."),
                          ("loc_y", "number", "Dimension line location Y.")),
                    "x1", "y1", "x2", "y2", "loc_x", "loc_y"),

                Def("add_tag",
                    "Add a leader + text tag pointing at [x,y] (A-ANNO).",
                    Props(("x", "number", "Point the tag arrow touches, X."),
                          ("y", "number", "Point the tag arrow touches, Y."),
                          ("text", "string", "Tag text."),
                          ("land_x", "number", "Leader landing X; default offset up-right."),
                          ("land_y", "number", "Leader landing Y.")),
                    "x", "y", "text"),

                Def("update_views",
                    "Force-rebuild every stored live section/elevation view now (they normally regenerate on idle).",
                    Props()),

                Def("read_lsp_script",
                    "LISP-EDITORIAL fallback, step 1 (use ONLY when no CC tool expresses the change): read the " +
                    "INDEX of a floor's canonical .lsp — every drawable object as an id-tagged region (block id, " +
                    "line range, label). The script is a deterministic export of the model in an entmake dialect; " +
                    "regions are edited with apply_lsp_edit.",
                    Props(("floor", "string", "Floor spec (ground / L1 / name); omit = active floor, else the host drawing."))),

                Def("read_lsp_region",
                    "LISP-EDITORIAL step 2: read the exact SOURCE of one script region — by block_id, or the " +
                    "editable blocks nearest [near_x,near_y] in host mm (e.g. the stair you just resolved). Emit " +
                    "your SEARCH/REPLACE diff against THIS text, verbatim. Coordinates inside are FILE coordinates " +
                    "(host = file + the xref shift printed in the result).",
                    Props(("floor", "string", "Floor spec; omit = active floor / host."),
                          ("block_id", "string", "Exact block id from read_lsp_script (optional)."),
                          ("near_x", "number", "Host X to find the nearest editable blocks (optional)."),
                          ("near_y", "number", "Host Y."))),

                Def("apply_lsp_edit",
                    "LISP-EDITORIAL step 3 — MUTATING, gated: apply SEARCH/REPLACE diff block(s) to ONE region of " +
                    "a floor's canonical .lsp and reload it idempotently (every entity of that region is erased " +
                    "and recreated from the edited text; walls re-heal; a .ccbak checkpoint of the DWG is taken " +
                    "first). Region-scoped only — the SEARCH text must match the region's CURRENT source exactly. " +
                    "Diff format:\n<<<<<<< SEARCH\n(exact current lines)\n=======\n(new lines)\n>>>>>>> REPLACE\n" +
                    "Call ONLY after showing the user the diff and getting their explicit approval (confirm=true).",
                    Props(("floor", "string", "Floor spec; omit = active floor / host."),
                          ("block_id", "string", "The region to edit (from read_lsp_script/read_lsp_region)."),
                          ("diff", "string", "One or more SEARCH/REPLACE blocks against the region's current source."),
                          ("confirm", "boolean", "Must be true, and only after the user approved the shown diff.")),
                    "block_id", "diff", "confirm"),

                Def("ask_user",
                    "Ask the user ONE question with 2-4 short answer OPTIONS — rendered in the chat as " +
                    "clickable choice buttons (the free-text box stays available too). Use this INSTEAD of " +
                    "asking in prose whenever a decision is needed to proceed and the answers are enumerable " +
                    "(ambiguous target candidates, which room, yes/no, a size choice). After the call, END " +
                    "your turn with one short sentence pointing at the question — the user's click arrives " +
                    "as their next message. Do not repeat the options in prose.",
                    Props(("question", "string", "The complete question, ending with a question mark."),
                          ("options", "string", "2-4 short options separated by '|', e.g. \"Yes|No\" or " +
                                                "\"Kitchen|Bed Room 2|Somewhere else\".")),
                    "question", "options"),

                Def("create_drawing",
                    "Create a WORK FILE on disk: make the folder if it does not exist, create a fresh .dwg " +
                    "inside it and SWITCH to it as the active drawing — use when the user wants the work in " +
                    "its own project file/folder instead of the current general drawing. Never overwrites: " +
                    "an existing file is refused (switch_drawing opens it instead). All further tools act on " +
                    "the new drawing.",
                    Props(("folder", "string", "Absolute folder path — created if missing, e.g. " +
                                               "C:\\Projects\\Sharma-House."),
                          ("name", "string", "The new drawing's file name, with or without .dwg.")),
                    "folder", "name"),

                Def("switch_drawing",
                    "Switch the active drawing TAB: pass a fragment of an open tab's file name to activate " +
                    "it, or the full path of an existing .dwg to open it in a new tab. When nothing matches, " +
                    "the error lists the open tabs. All further tools act on the activated drawing.",
                    Props(("name", "string", "Open-tab file-name fragment, or a full .dwg path to open.")),
                    "name"),

                Def("export_sheets",
                    "EXPORT/PUBLISH the drawing as a plot-ready SHEET SET: creates a NEW dwg beside the " +
                    "drawing containing a cover sheet (project title + sheet index), one titled plan sheet " +
                    "per floor (the plan XREF'd in through a locked viewport at a standard scale) and a " +
                    "schedules sheet (door/window/stair/room tables tallied from the real objects). Every " +
                    "title-block field (PROJECT, CLIENT, SCALE, DATE, DRAWN BY, SHEET NO) is an editable " +
                    "text placeholder — pass the values you know. Use when the user asks to 'export', " +
                    "'make sheets', 'prepare for print/PDF' or similar. The drawing must be SAVED (the " +
                    "sheets reference it by xref). Re-running REPLACES a previous Glenley-generated sheet " +
                    "file; any other existing file is refused, never overwritten. The current drawing is " +
                    "NOT modified.",
                    Props(("file", "string", "Output file name, with or without .dwg (default " +
                                             "'<drawing>-sheets.dwg', created beside the drawing)."),
                          ("paper", "string", "Sheet size: A1 (default), A2 or A3 — landscape."),
                          ("scale", "number", "Plan scale denominator, e.g. 100 for 1:100 " +
                                              "(default: auto-fit per sheet from the plan extents)."),
                          ("project", "string", "Project name for the title block (default: project " +
                                                "manifest name, else the drawing name)."),
                          ("client", "string", "Client name for the title block (default: placeholder)."),
                          ("drawn_by", "string", "Author name/initials for the title block."))),

                Def("ingest_review",
                    "Review the STAGED ingest candidates (the ghost overlay from ingest_image_plan / CCINGEST / " +
                    "CCTRACE / CCADOPT): list them, accept/reject one by its label, bulk-accept, or fix a " +
                    "candidate's width/name/type. Use action=list first — every candidate shows as label + " +
                    "description + confidence + notes. A MERGED LOOP note means a dividing wall is missing: " +
                    "reject that room, ingest_stage the missing wall and the corrected rooms, then build. " +
                    "Session-only — nothing touches the drawing until ingest_build.",
                    Props(("action", "string", "list | accept | reject | accept_all | fix"),
                          ("label", "string", "Candidate label from the listing (W3, O7, R16, C2, F5) — " +
                                              "required except for list / accept_all."),
                          ("width_mm", "number", "fix: new wall thickness / opening width / column size, REAL mm."),
                          ("name", "string", "fix: room name."),
                          ("room_type", "string", "fix: room type key (bedroom, kitchen, toilet …)."),
                          ("family", "string", "fix: opening family — door or window.")),
                    "action"),

                Def("ingest_stage",
                    "ADD a candidate the trace missed to the staged ingest session (it ghosts like the rest): a " +
                    "WALL (e.g. the dividing wall of a MERGED LOOP), a ROOM with explicit corners, or an OPENING. " +
                    "Coordinates in drawing units (host mm); widths in REAL mm. Staged as ACCEPTED with a note — " +
                    "the user still confirms the whole set before ingest_build.",
                    PropsWithPoints("points", "Wall centerline or room boundary [[x,y],…] (wall ≥2 points, room ≥3).",
                        ("kind", "string", "wall | room | opening"),
                        ("width_mm", "number", "Wall thickness or opening width, REAL mm (defaults: wall by " +
                                               "role, opening 900)."),
                        ("role", "string", "Wall role: EXT-WALLS or INT-WALLS; default INT-WALLS."),
                        ("name", "string", "Room name."),
                        ("room_type", "string", "Room type key (bedroom, kitchen …)."),
                        ("family", "string", "Opening family: door (default) or window."),
                        ("type_key", "string", "Opening type key (e.g. 'opening' for a cased " +
                                               "no-leaf gap, 'double-swing'); default: the family default."),
                        ("x", "number", "Opening centre X (host mm)."),
                        ("y", "number", "Opening centre Y (host mm).")),
                    "kind"),

                Def("ingest_build",
                    "MATERIALIZE the accepted ingest candidates as real CC objects (walls + heal, openings, " +
                    "rooms, columns, furniture, then a verify pass that re-reads the drawing) — the tool form of " +
                    "CCINGESTBUILD. Gated: call ONLY after showing the user what will be built and getting their " +
                    "explicit go-ahead in chat, then pass confirm=true. The turn's checkpoint covers the change " +
                    "(RESTORE undoes it).",
                    Props(("confirm", "boolean", "Must be true, and only after the user approved building.")),
                    "confirm"),

                Def("ingest_image_plan",
                    "Interpret a floor-plan IMAGE and stage it as ingest candidates (Stage 23 pipeline): attaches " +
                    "the image as an underlay at (base_x, base_y), vectorizes it with AI vision, calibrates the " +
                    "scale, rescales the underlay to true millimetres and shows ghost candidates + a listing. " +
                    "Uses the image the user most recently ATTACHED IN CHAT unless 'path' names a file. The tool " +
                    "parses printed dimensions AND written room sizes (\"9'-4\\\" x 10'-6\\\"\") ITSELF and takes " +
                    "their MEDIAN as the scale, DRAFTS the wall runs the vision trace missed from the room boxes " +
                    "(deduped against the traced walls, flagged 'drafted' for review), then RESHAPES the wobbly " +
                    "hand-drawn geometry onto a rectilinear grid so the built spans equal the WRITTEN sizes (the " +
                    "written numbers win over the traced pixels) — so you do NOT need to convert feet yourself. " +
                    "Scale is MANDATORY: pass mm_per_px only when the user gave a known distance and the drawing " +
                    "has no printed dimensions or room sizes (real mm of a span ÷ its pixel length); otherwise the " +
                    "written numbers set it; with neither, the call fails — ask the user for a known distance. " +
                    "NOTHING is built: the user reviews with CCINGESTREVIEW and builds with CCINGESTBUILD — always " +
                    "tell them that, and surface any DIMENSION CONFLICT / DRAFTED / ROOM SIZE MISMATCH / IMAGE " +
                    "COVERAGE notes so they can fix a mislabelled dimension, a mis-sized room or an unconfirmed " +
                    "drafted wall before building.",
                    Props(("path", "string", "Optional image file path; omit to use the image attached in chat."),
                          ("base_x", "number", "Underlay base point X (host mm); default 0."),
                          ("base_y", "number", "Underlay base point Y (host mm); default 0."),
                          ("mm_per_px", "number", "Millimetres per image pixel — pass ONLY when the plan has no " +
                                                  "printed dimensions but the user gave a known distance. Omit " +
                                                  "when the drawing is dimensioned; the printed dimensions win."))),

                Def("generate_layout",
                    "DESIGN a residential floor plan from a minimal brief with the deterministic layout " +
                    "engine (Stages 29-30) — USE THIS instead of drawing walls yourself whenever the user " +
                    "asks for a house/apartment/BHK design. It synthesizes the room program, solves a zoned " +
                    "layout (living+balcony fronting, dining hub distributing through a COMPACT corridor " +
                    "stub — never a space-wasting band — master + bedrooms at full depth, toilets stacked " +
                    "back-to-back, corner-hinged doors, windows), FURNISHES every room (beds, wardrobes, " +
                    "sofa, dining set, kitchen counter run, WC fixtures, a foyer shoe-rack/showcase at the " +
                    "entrance) and STAGES it all as ghost candidates — NOTHING is built. Then: show the user " +
                    "the listing, adjust via ingest_review/ingest_stage (reject unwanted furniture pieces), " +
                    "and only after their explicit go-ahead call ingest_build confirm=true (rooms are staged " +
                    "too — detect_rooms is NOT needed). After building, run critique_plan. Residential 1-4 " +
                    "BHK only; anything else gets a teaching error routing to the manual draw_wall flow.",
                    Props(("bhk", "number", "Bedroom count including the master, 1..4 ('3BHK' = 3)."),
                          ("width_mm", "number", "Overall envelope width, mm. Omit BOTH width and depth to " +
                                                 "derive a fitting footprint from the program."),
                          ("depth_mm", "number", "Overall envelope depth, mm (the fronting edge is a width " +
                                                 "edge)."),
                          ("toilets", "number", "Total toilets (default 1BHK:1, 2/3BHK:2, 4BHK:3 — common + " +
                                                "en-suites)."),
                          ("extras", "string", "Comma list: balcony, no-balcony, study, utility, stair. " +
                                               "Balcony and utility come standard for 2BHK+ ('no-balcony' " +
                                               "opts out). Pass 'stair' for a duplex/multi-storey floor (or " +
                                               "when the user asks for a staircase) — the required U stair " +
                                               "is staged and auto-sited against the shell's exterior wall " +
                                               "during the build; never added uninvited."),
                          ("entrance", "string", "Envelope edge the plan FRONTS (balcony/living face): S " +
                                                 "(default) | N | E | W. With a balcony the entrance door " +
                                                 "lands on the adjacent side wall by the foyer."),
                          ("base_x", "number", "Layout origin X (host mm); default 0."),
                          ("base_y", "number", "Layout origin Y (host mm); default 0."),
                          ("variant", "integer", "Arrangement variant 0-5 (default 0). The same brief + " +
                                                 "variant always yields the IDENTICAL plan; a different " +
                                                 "variant is a genuinely different arrangement (odd = the " +
                                                 "plan mirrors left-right; variant/2 picks the furnishing " +
                                                 "set). When the user asks for another option, regenerate " +
                                                 "with replace=true and the next variant."),
                          ("replace", "boolean", "true = discard an open staging session's unbuilt " +
                                                 "candidates and stage this layout instead.")),
                    "bhk"),

                Def("critique_plan",
                    "SCORE the design quality of the plan as built (Stage 29): grid-itis (rooms of different " +
                    "programs at near-identical sizes), stretched proportions, habitable rooms without " +
                    "daylight, scattered plumbing, bedrooms opening straight off the living, plus the full " +
                    "circulation/adjacency/clearance roll-up — every finding carries the measured value and " +
                    "the fixing call. ANALYSIS ONLY (fail points ghost-highlighted). Run it after building " +
                    "or editing a design and FIX every FAIL finding before presenting the result.",
                    Props(("floor", "string", "Floor to critique (name/index/file as read_drawing takes); " +
                                              "omit to critique every floor (or the host plan)."))),
            };
        }

        // ---- execution (main thread; exceptions handled by the executor) ----

        internal static string Execute(string name, JsonObject a)
        {
            switch ((name ?? "").ToLowerInvariant())
            {
                case "read_drawing": return ReadDrawing(a);
                case "resolve_target": return ResolveTarget(a);
                case "analyze_circulation": return CirculationRunner.Run(Str(a, "floor"));
                case "check_adjacency": return DesignRunner.RunAdjacency(Str(a, "floor"), Str(a, "building"));
                case "check_clearances": return DesignRunner.RunClearances(Str(a, "floor"));
                case "score_placement":
                {
                    List<Point3d> cand = Pts(a, "points");
                    (double sw, double sd, string sNote) = Advisor.StairFootprint(
                        Str(a, "element", "stair"), Num(a, "width", 1000), Num(a, "depth", 2000));
                    return sNote + DesignRunner.RunPlacement(Str(a, "floor"),
                        Str(a, "element", "stair"), sw, sd, cand.Count > 0 ? cand : null);
                }
                case "propose_placements":
                {
                    List<Point3d> prop = Pts(a, "points");
                    (double pw, double pd, string pNote) = Advisor.StairFootprint(
                        Str(a, "element", "stair"), Num(a, "width", 1000), Num(a, "depth", 2000));
                    return pNote + Advisor.Propose(Str(a, "floor"), Str(a, "element", "stair"),
                        pw, pd, prop.Count > 0 ? prop : null);
                }
                case "place_proposal":
                    return Advisor.Place(Int(a, "option", 0), Bool(a, "confirm", false));
                case "draw_wall": return DrawWall(a);
                case "edit_wall": return EditWall(a);
                case "create_column_layout": return CreateColumnLayout(a);
                case "delete_columns": return DeleteColumns(a);
                case "delete_objects": return DeleteObjects(a);
                case "delete_grid": return DeleteGrid(a);
                case "draw_grid": return DrawGrid(a);
                case "draw_section": return DrawSection(a);
                case "draw_elevation": return DrawElevation(a);
                case "add_door": return PlaceOpening("door", a);
                case "add_window": return PlaceOpening("window", a);
                case "swap_opening": return EditOpening(a, delete: false);
                case "delete_opening": return EditOpening(a, delete: true);
                case "setup_project":
                    return ProjectScaffold.Run(
                        a.ContainsKey("project") ? Str(a, "project") : null,
                        Int(a, "floors", 1), a.ContainsKey("names") ? Str(a, "names") : null,
                        Num(a, "height", 0), Num(a, "base_x", 0), Num(a, "base_y", 0),
                        Num(a, "spacing", 40000));
                case "detect_rooms": return DetectRooms(a);
                case "create_room": return CreateRoom(a);
                case "tag_room_areas": return TagRoomAreas(a);
                case "furnish_room": return FurnishRoom(a);
                case "draw_stair": return DrawStair(a);
                case "draw_beam": return DrawStruct(a, beam: true);
                case "draw_slab": return DrawStruct(a, beam: false);
                case "hatch_area": return HatchArea(a);
                case "place_component": return PlaceComponent(a);
                case "add_dimension": return AddDimension(a);
                case "add_tag": return AddTag(a);
                case "update_views": return UpdateViews();
                case "read_lsp_script": return ReadLspScript(a);
                case "read_lsp_region": return ReadLspRegion(a);
                case "apply_lsp_edit": return ApplyLspEdit(a);
                case "ingest_image_plan":
                    return ImageCommands.RunPipeline(
                        a.ContainsKey("path") ? Str(a, "path") : AgentPalette.LastChatImagePath,
                        new Point3d(Num(a, "base_x", 0), Num(a, "base_y", 0), 0),
                        a.ContainsKey("mm_per_px") ? Num(a, "mm_per_px", 0) : (double?)null);
                case "ask_user": return AskUser(a);
                case "create_drawing": return CreateDrawing(a);
                case "switch_drawing": return SwitchDrawing(a);
                case "export_sheets": return ExportSheets(a);
                case "ingest_review": return IngestReview(a);
                case "ingest_stage": return IngestStage(a);
                case "ingest_build": return IngestBuild(a);
                case "generate_layout": return GenerateLayout(a);
                case "copy_objects": return CopyObjects(a);
                case "critique_plan": return CritiqueRunner.Run(Str(a, "floor"));
                default:
                    return $"error: '{name}' is not a registered Glenley tool — only the deterministic CC command " +
                           "tools may be called (no free drawing, no raw entities).";
            }
        }

        // ---- read-only tools ----

        private static string ReadDrawing(JsonObject a)
        {
            string s = DrawingSummary.Build();
            string floor = Str(a, "floor");
            if (floor.Length > 0)
            {
                Txn.Run((tr, db) =>
                {
                    FloorTarget? t = FloorReader.Resolve(tr, db, floor, out string err);
                    s += t == null ? "\n" + err : "\n" + FloorReader.Read(tr, db, t).Summary();
                });
            }
            return s;
        }

        private static string ResolveTarget(JsonObject a)
        {
            string req = Str(a, "request");
            if (req.Length == 0)
                return "error: request text required";
            ResolvedIntent intent = Txn.Run((tr, db) => TargetFinder.Resolve(tr, db, req));
            if (intent.TargetPoints.Count > 0)
                DryRunHighlight.Show(intent.TargetPoints);
            return intent.Report.TrimEnd() + "\nResolvedIntent: " + intent.ToJson();
        }

        // ---- walls / columns / grid ----

        private static string DrawWall(JsonObject a)
        {
            List<Point3d> pts = Pts(a, "points");
            if (pts.Count < 2)
                return "error: need at least two [x,y] points";
            string role = Str(a, "role").StartsWith("int", StringComparison.OrdinalIgnoreCase)
                ? "INT-WALLS" : "EXT-WALLS";
            double width = Num(a, "width", role == "INT-WALLS" ? 150.0 : 200.0);
            bool hatch = Bool(a, "hatch", false);

            // Stage 13 routing — a wall drawn over a floor xref belongs in the floor FILE.
            ProjectEdit.FloorHit? hitOrNull = null;
            Txn.Run((tr, db) => hitOrNull = ProjectEdit.HitTest(tr, db, pts[0]));
            if (hitOrNull != null)
            {
                ProjectEdit.FloorHit hit = hitOrNull;
                List<Point3d> filePts = pts.Select(p => p - hit.Offset).ToList();
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                {
                    WallBuilder.CreateAxis(t, d, filePts, width, role, hatch);
                    WallHealer.HealAll(t, d);
                    RoomBuilder.RefreshDb(t, d);   // the floor's rooms follow its walls
                });
                return ok
                    ? $"wall drawn into {hit.File} ({role}, w {width:0.#}, {pts.Count} points); the xref reloads automatically"
                    : $"error: wall creation in {hit.File} failed";
            }

            Guid id = Guid.Empty;
            WallReactor.Suspend();
            try { Txn.Run((tr, db) => id = WallBuilder.CreateAxis(tr, db, pts, width, role, hatch)); }
            finally { WallReactor.Resume(); }
            WallHealer.Heal();
            WallReactor.Start();
            return $"wall drawn: {pts.Count} points, width {width:0.#}, {role}";
        }

        /// <summary>Move/extend/shorten/reshape an EXISTING wall by replacing its centerline
        /// outright — the deterministic path that used to force every wall edit through the
        /// LISP-editorial round-trip (read_lsp_script/read_lsp_region/apply_lsp_edit) even for a
        /// plain "shift this wall 1m" request.</summary>
        private static string EditWall(JsonObject a)
        {
            List<Point3d> at = Pts(a, "at");
            if (at.Count == 0)
                return "error: pass at:[[x,y]] — one point on/near the wall's CURRENT centerline " +
                       "(from resolve_target or read_drawing)";
            List<Point3d> newPts = Pts(a, "points");
            if (newPts.Count < 2)
                return "error: need at least two [x,y] points for the wall's NEW centerline";
            double newWidth = Num(a, "width", 0);
            Point3d pick = at[0];

            // Stage 13 routing — the wall may live in a floor xref; edit it in that floor's FILE.
            ProjectEdit.FloorHit? hitOrNull = null;
            Txn.Run((tr, db) => hitOrNull = ProjectEdit.HitTest(tr, db, pick));
            if (hitOrNull != null)
            {
                ProjectEdit.FloorHit hit = hitOrNull;
                Point3d filePick = pick - hit.Offset;
                List<Point3d> filePts = newPts.Select(p => p - hit.Offset).ToList();
                string? error = null;
                var reflow = new List<string>();
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                {
                    error = SetWallCenterline(t, d, filePick, filePts, newWidth);
                    if (error == null)
                    {
                        WallHealer.HealAll(t, d);
                        // The floor's rooms — and their furniture — follow the shifted wall.
                        reflow = RoomBuilder.RefreshDb(t, d);
                    }
                });
                if (!ok)
                    return $"error: wall edit in {hit.File} failed";
                return error ?? $"wall centerline updated in {hit.File} ({newPts.Count} points); " +
                                 "the xref reloads automatically" +
                                 (reflow.Count > 0 ? "\n" + string.Join("\n", reflow) : "");
            }

            string? hostError = null;
            WallReactor.Suspend();
            try { Txn.Run((tr, db) => hostError = SetWallCenterline(tr, db, pick, newPts, newWidth)); }
            finally { WallReactor.Resume(); }
            if (hostError != null)
                return hostError;
            var notes = new List<string>();
            WallReactor.Suspend();
            try
            {
                Txn.Run((tr, db) => WallHealer.HealAll(tr, db));
                Txn.Run((tr, db) => notes = RoomBuilder.RefreshDb(tr, db));
            }
            finally { WallReactor.Resume(); }
            WallReactor.Start();
            return $"wall centerline updated: {newPts.Count} points" +
                   (newWidth > 1.0 ? $", width {newWidth:0.#}" : "") +
                   (notes.Count > 0 ? "\n" + string.Join("\n", notes) : "");
        }

        /// <summary>Find the wall nearest <paramref name="pick"/> and replace its centerline
        /// (and optionally its width) in place — same XData GUID, so hosted openings and any
        /// room boundary traced from this wall re-home/re-trace on the next heal instead of
        /// orphaning. Returns null on success, an "error: …" string otherwise.</summary>
        private static string? SetWallCenterline(Transaction tr, Database db, Point3d pick,
            List<Point3d> newPts, double newWidth)
        {
            ObjectId? axisId = FindWallAxisId(tr, db, pick);
            if (axisId == null)
                return "error: no wall found near that point — pass at:[[x,y]] closer to the wall's " +
                       "centerline (use resolve_target or read_drawing to get its exact coordinates)";

            var pl = (Polyline)tr.GetObject(axisId.Value, OpenMode.ForWrite);
            if (!WallXData.ReadAxis(pl, out Guid id, out string role, out double width, out bool fill))
                return "error: the found entity isn't a valid wall axis";

            while (pl.NumberOfVertices > newPts.Count)
                pl.RemoveVertexAt(pl.NumberOfVertices - 1);
            for (int i = 0; i < newPts.Count; i++)
            {
                var p2 = new Point2d(newPts[i].X, newPts[i].Y);
                if (i < pl.NumberOfVertices)
                    pl.SetPointAt(i, p2);
                else
                    pl.AddVertexAt(i, p2, 0, 0, 0);
            }
            if (newWidth > 1.0)
                width = newWidth;
            pl.XData = WallXData.AxisXData(id, role, width, fill);
            return null;
        }

        /// <summary>Nearest wall axis to a pick point, within a tolerance scaled to the wall's own
        /// width (mirrors OpeningData.FindHostWall's tolerance so "on the wall" means the same
        /// thing everywhere).</summary>
        private static ObjectId? FindWallAxisId(Transaction tr, Database db, Point3d pick)
        {
            ObjectId? best = null;
            double bestDist = double.MaxValue;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || WallXData.Marker(ent) != WallXData.AxisMarker)
                    continue;
                if (!WallXData.ReadAxis(ent, out _, out _, out double width, out _))
                    continue;
                List<Point3d> centerline = WallXData.ReadCenterline(ent);
                if (centerline.Count < 2)
                    continue;
                WallBuilder.ClosestAlong(centerline, pick, out _, out double perp);
                double tol = Math.Max(width * 0.5 + 150.0, 600.0);
                if (perp <= tol && perp < bestDist)
                {
                    bestDist = perp;
                    best = oid;
                }
            }
            return best;
        }

        private static string CreateColumnLayout(JsonObject a)
        {
            List<Point3d> pts = Pts(a, "points");
            if (pts.Count == 0)
                return "error: no [x,y] points given";
            double w = Num(a, "width", Config.ColumnSize);
            double d = Num(a, "depth", w);
            bool round = Bool(a, "round", false);
            bool poche = Bool(a, "poche", true);   // structural columns read solid in plan
            bool replace = Bool(a, "replace", true);
            double tol = Math.Max(Math.Max(w, d), 300.0);

            // Stage 13 routing — group the points by where they live (host vs each floor file),
            // so a column dropped on a floor xref lands IN that floor's DWG and its own reads,
            // heals and sections all see it.
            var hostPts = new List<Point3d>();
            var byFile = new Dictionary<string, (string File, Vector3d Off, List<Point3d> FilePts)>(StringComparer.OrdinalIgnoreCase);
            foreach (Point3d p in pts)
            {
                ProjectEdit.FloorHit? hit = null;
                Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, p));
                if (hit == null)
                {
                    hostPts.Add(p);
                    continue;
                }
                if (!byFile.TryGetValue(hit.AbsPath, out (string File, Vector3d Off, List<Point3d> FilePts) g))
                {
                    g = (hit.File, hit.Offset, new List<Point3d>());
                    byFile[hit.AbsPath] = g;
                }
                g.FilePts.Add(p - hit.Offset);
            }

            int placed = 0, replaced = 0;
            var where = new List<string>();

            // Replacement must also sweep the HOST at every point — earlier/manual columns may sit
            // there on top of the xref (CCCOL places host-side).
            if (replace)
            {
                WallReactor.Suspend();
                try { Txn.Run((tr, db) => replaced += EraseColumnsNear(tr, db, pts, tol)); }
                finally { WallReactor.Resume(); }
            }

            foreach (KeyValuePair<string, (string File, Vector3d Off, List<Point3d> FilePts)> kv in byFile)
            {
                List<Point3d> filePts = kv.Value.FilePts;
                int rep = 0;
                bool ok = ProjectEdit.EditFloor(kv.Key, (t, fdb) =>
                {
                    if (replace)
                        rep = EraseColumnsNear(t, fdb, filePts, tol);
                    foreach (Point3d p in filePts)
                        ColumnCommands.PlaceColumn(t, fdb, p, w, d, round, poche);
                    WallHealer.HealAll(t, fdb);
                });
                if (!ok)
                    return $"error: column placement in {kv.Value.File} failed" +
                           (placed > 0 ? $" ({placed} already placed elsewhere)" : "");
                replaced += rep;
                placed += filePts.Count;
                where.Add($"{filePts.Count} into {kv.Value.File}");
            }

            if (hostPts.Count > 0)
            {
                WallReactor.Suspend();
                try
                {
                    Txn.Run((tr, db) =>
                    {
                        foreach (Point3d p in hostPts)
                            ColumnCommands.PlaceColumn(tr, db, p, w, d, round, poche);
                    });
                }
                finally { WallReactor.Resume(); }
                placed += hostPts.Count;
                where.Add($"{hostPts.Count} in the host drawing");
            }

            WallHealer.Heal();
            WallReactor.Start();
            return $"{placed} column(s) placed ({(round ? $"round Ø{w:0.#}" : $"{w:0.#}x{d:0.#}")}" +
                   $"{(poche ? ", solid poché" : "")}) — {string.Join(", ", where)}" +
                   (replaced > 0 ? $"; {replaced} existing column(s) at those points replaced" : "") +
                   "; walls healed around them";
        }

        private static string DeleteColumns(JsonObject a)
        {
            List<Point3d> pts = Pts(a, "points");
            if (pts.Count == 0)
                return "error: no [x,y] points given";
            double tol = Num(a, "tolerance", 600.0);

            int erased = 0;
            // Host first (manual/legacy columns live here even over an xref)…
            WallReactor.Suspend();
            try { Txn.Run((tr, db) => erased += EraseColumnsNear(tr, db, pts, tol)); }
            finally { WallReactor.Resume(); }

            // …then each floor file under the points.
            var byFile = new Dictionary<string, (string File, List<Point3d> FilePts)>(StringComparer.OrdinalIgnoreCase);
            foreach (Point3d p in pts)
            {
                ProjectEdit.FloorHit? hit = null;
                Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, p));
                if (hit == null)
                    continue;
                if (!byFile.TryGetValue(hit.AbsPath, out (string File, List<Point3d> FilePts) g))
                {
                    g = (hit.File, new List<Point3d>());
                    byFile[hit.AbsPath] = g;
                }
                g.FilePts.Add(p - hit.Offset);
            }
            foreach (KeyValuePair<string, (string File, List<Point3d> FilePts)> kv in byFile)
            {
                int n = 0;
                ProjectEdit.EditFloor(kv.Key, (t, fdb) =>
                {
                    n = EraseColumnsNear(t, fdb, kv.Value.FilePts, tol);
                    if (n > 0)
                        WallHealer.HealAll(t, fdb);
                });
                erased += n;
            }

            WallHealer.Heal();
            WallReactor.Start();
            return erased > 0
                ? $"{erased} column(s) deleted; walls healed back"
                : $"error: no columns found within {tol:0}mm of the given point(s)";
        }

        private static string DeleteObjects(JsonObject a)
        {
            string kind = Str(a, "kind", "any").ToLowerInvariant();
            if (kind == "furniture" || kind == "fixture")
                kind = "component";   // furniture/fixtures ARE components (ComponentStore records)
            if (kind == "view" || kind == "elevation")
                kind = "section";     // one kind for stored section/elevation views
            if (kind == "sketch" || kind == "line" || kind == "untagged")
                kind = "plain";       // hand-drawn geometry with no Glenley identity
            if (kind == "sched" || kind == "schedule" || kind == "schedules"
                || kind == "table" || kind == "tables")
            {
                // The schedule stack is ONE object at one anchor — no points needed; deleting it
                // also clears the anchor so no later heal re-creates it (field bug: erased
                // tables resurrected on the next model change).
                int n = 0;
                WallReactor.Suspend();
                try { Txn.Run((tr, db) => n = Schedules.Delete(tr, db)); }
                finally { WallReactor.Resume(); }
                WallReactor.Start();
                return n > 0
                    ? $"{n} schedule table(s) deleted and their auto-refresh anchor cleared — " +
                      "nothing will re-create them until CCSCHED places schedules again"
                    : "error: no schedule tables exist — the user places them with CCSCHED";
            }
            List<Point3d> pts = Pts(a, "points");
            if (pts.Count == 0)
                return "error: no [x,y] points given";
            double tol = Num(a, "tolerance", 1000.0);

            int erased = 0;
            var what = new List<string>();

            // Host first (misplaced objects and legacy geometry live here even over an xref)…
            WallReactor.Suspend();
            try { Txn.Run((tr, db) => erased += EraseObjectsNear(tr, db, pts, tol, kind, what)); }
            finally { WallReactor.Resume(); }

            // …then each floor file under the points.
            var byFile = new Dictionary<string, (string File, List<Point3d> FilePts)>(StringComparer.OrdinalIgnoreCase);
            foreach (Point3d p in pts)
            {
                ProjectEdit.FloorHit? hit = null;
                Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, p));
                if (hit == null)
                    continue;
                if (!byFile.TryGetValue(hit.AbsPath, out (string File, List<Point3d> FilePts) g))
                {
                    g = (hit.File, new List<Point3d>());
                    byFile[hit.AbsPath] = g;
                }
                g.FilePts.Add(p - hit.Offset);
            }
            foreach (KeyValuePair<string, (string File, List<Point3d> FilePts)> kv in byFile)
            {
                int n = 0;
                ProjectEdit.EditFloor(kv.Key, (t, fdb) =>
                {
                    n = EraseObjectsNear(t, fdb, kv.Value.FilePts, tol, kind, what);
                    if (n > 0)
                    {
                        WallHealer.HealAll(t, fdb);
                        RoomBuilder.RefreshDb(t, fdb);   // the floor's rooms follow the removal
                    }
                });
                erased += n;
            }

            WallHealer.Heal();
            WallReactor.Start();
            return erased > 0
                ? $"{erased} entity(ies) deleted ({string.Join(", ", what.Distinct())}); walls healed"
                : $"error: no matching {(kind == "any" ? "Glenley/editorial" : kind)} objects within {tol:0}mm of the given point(s)";
        }

        /// <summary>Erase Glenley-tagged / editorial-stamped entities near the points. An editorial
        /// hit takes its whole region (same CARSON_LSP stamp) with it; a stair takes its record +
        /// schedules; a column takes its poché.</summary>
        private static int EraseObjectsNear(Transaction tr, Database db, List<Point3d> pts, double tol,
            string kind, List<string> what)
        {
            // A-AREA (room boundaries) is locked (see LayerStandards.Standard) so a deliberate
            // delete_objects here — the one legitimate erase path outside RoomBuilder.Draw's own
            // regen — needs it unlocked for its duration.
            LayerStandards.SetLocked(tr, db, RoomBuilder.BoundaryLayer, false);
            try { return EraseObjectsNearCore(tr, db, pts, tol, kind, what); }
            finally { LayerStandards.SetLocked(tr, db, RoomBuilder.BoundaryLayer, true); }
        }

        /// <summary>Erase the wall NEAREST each point (centerline distance, not bbox-centre — a
        /// long wall's bbox centre is rarely near the click). NEAREST-ONLY is the contract:
        /// "delete the wall at this point" used to erase EVERY wall within tolerance, and aimed
        /// at a 1 m scrap near the origin it also took the whole exterior loop (its centerline
        /// ran 100 mm from the pick, well inside the 1000 mm default) plus every hosted door and
        /// window — the field session then had to rebuild the shell by hand. Each deleted wall is
        /// named in the result (role, length, span) so an unexpected victim is visible instantly.
        /// The AXIS master lives on CENTERLINE, which is never locked, so no lock juggling is
        /// needed; EXT/INT-WALLS unlock only around the caller's own WallHealer.Heal/HealAll
        /// regen. Openings hosted on a deleted wall silently orphan on the next heal (WallHealer
        /// just skips them), so their STORE RECORDS are removed here too — otherwise they linger
        /// invisibly forever.</summary>
        private static int EraseWallsNear(Transaction tr, Database db, List<Point3d> pts, double tol,
            List<string> what)
        {
            var bt0 = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms0 = (BlockTableRecord)tr.GetObject(bt0[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var axes = new List<(ObjectId Oid, Guid Id, string Role, double Width, List<Point3d> Cl)>();
            foreach (ObjectId oid in ms0)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased
                    || WallXData.Marker(ent) != WallXData.AxisMarker)
                    continue;
                if (!WallXData.ReadAxis(ent, out Guid id, out string role, out double width, out _))
                    continue;
                List<Point3d> cl = WallXData.ReadCenterline(ent);
                if (cl.Count < 2)
                    continue;
                axes.Add((oid, id, role, width, cl));
            }

            var toErase = new List<ObjectId>();
            var wallIds = new HashSet<Guid>();
            foreach (Point3d p in pts)
            {
                int best = -1;
                double bestPerp = double.MaxValue;
                for (int i = 0; i < axes.Count; i++)
                {
                    WallBuilder.ClosestAlong(axes[i].Cl, p, out _, out double perp);
                    if (perp <= Math.Max(axes[i].Width / 2 + tol, tol) && perp < bestPerp)
                    {
                        bestPerp = perp;
                        best = i;
                    }
                }
                if (best < 0 || wallIds.Contains(axes[best].Id))
                    continue;
                toErase.Add(axes[best].Oid);
                wallIds.Add(axes[best].Id);
                Point3d a = axes[best].Cl[0], b = axes[best].Cl[axes[best].Cl.Count - 1];
                double len = 0;
                for (int i = 0; i + 1 < axes[best].Cl.Count; i++)
                    len += axes[best].Cl[i].DistanceTo(axes[best].Cl[i + 1]);
                what.Add($"wall {axes[best].Role} {len / 1000.0:0.0}m " +
                         $"({a.X:0},{a.Y:0})->({b.X:0},{b.Y:0})");
            }
            if (toErase.Count == 0)
                return 0;

            foreach (ObjectId oid in toErase)
                ((Entity)tr.GetObject(oid, OpenMode.ForWrite)).Erase();

            var goneOpenings = new HashSet<Guid>();
            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
                if (wallIds.Contains(o.HostId))
                {
                    OpeningStore.Remove(tr, db, o.Id);
                    goneOpenings.Add(o.Id);
                }

            // The symbol entity must go too, in the SAME pass: WallHealer's next heal runs
            // BackfillMissingOpenings BEFORE erasing symbols — its whole job is resurrecting a
            // record from a symbol that outlived it (protects against undo-desync), so a still-
            // present door/window symbol would silently re-create the very record just removed.
            if (goneOpenings.Count > 0)
                foreach (ObjectId oid in ms0)
                {
                    if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased
                        || WallXData.Marker(ent) != WallXData.SymMarker
                        || !WallXData.TryReadSymbolId(ent, out Guid sid) || !goneOpenings.Contains(sid))
                        continue;
                    ent.UpgradeOpen();
                    ent.Erase();
                }

            if (goneOpenings.Count > 0)
                what.Add($"+ {goneOpenings.Count} hosted opening(s)");
            return toErase.Count;
        }

        private static int EraseObjectsNearCore(Transaction tr, Database db, List<Point3d> pts, double tol,
            string kind, List<string> what)
        {
            // FIELD FIX — there was NO way to delete a wall: AxisMarker/FaceMarker were absent
            // from the kind map below, so "any" (and every other kind) always skipped them, and
            // the user's delete silently did nothing while the wall sat there looking "locked".
            // Wall deletion is opt-in (kind:"wall", like hatch/room/plain) since it's structural —
            // and it needs a CENTERLINE-distance match, not the generic bbox-centre test every
            // other kind uses below (a long wall's bbox centre is rarely near the click point).
            if (kind == "wall")
                return EraseWallsNear(tr, db, pts, tol, what);

            var kinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { WallXData.StairMarker, "stair" },
                { WallXData.CompMarker, "component" },
                { WallXData.ColMarker, "column" },
                { WallXData.BeamMarker, "beam" },
                { WallXData.SlabMarker, "slab" },
                { WallXData.PlinthMarker, "plinth" },
                { WallXData.ParapetMarker, "parapet" },
                { WallXData.SectionMarker, "section" },   // one entity of a view takes the WHOLE view
            };

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var ids = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                ids.Add(oid);

            int erased = 0;
            bool stairGone = false;
            var colCentres = new List<Point3d>();
            var stamps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var roomIds = new HashSet<Guid>();
            var viewIds = new HashSet<Guid>();

            foreach (ObjectId oid in ids)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased)
                    continue;
                string? marker = null;
                try { marker = WallXData.Marker(ent); } catch { }
                string? stamp = LspScript.ReadStamp(ent);
                string? k = marker != null && kinds.TryGetValue(marker, out string kk) ? kk
                          : stamp != null ? "editorial" : null;
                // "hatch", "room" and "plain" are OPT-IN kinds — they never match the "any" sweep,
                // so a broad delete can't silently take wall poché, a room definition, or the
                // user's own hand-drawn linework with it.
                if (kind == "hatch")
                {
                    if (!(ent is Hatch))
                        continue;
                    k = "hatch";
                }
                else if (kind == "room")
                {
                    if (marker != WallXData.RoomMarker && marker != WallXData.RoomTagMarker
                        && marker != WallXData.FurnishMarker)
                        continue;
                    k = "room";
                }
                else if (kind == "plain")
                {
                    // Hand-drawn geometry: no Glenley marker, no editorial stamp, not an xref/block.
                    if (marker != null || stamp != null || ent is BlockReference)
                        continue;
                    k = "plain";
                }
                else if (k == null || (kind != "any" && kind != k))
                    continue;
                if (!TryCentre(ent, out Point3d c) || !pts.Any(p => p.DistanceTo(c) <= tol))
                    continue;

                if (k == "stair" && WallXData.TryReadId(ent, WallXData.StairMarker, out Guid sid))
                {
                    try { StairStore.Remove(tr, db, sid); } catch { }
                    stairGone = true;
                }
                if (k == "component" && WallXData.TryReadId(ent, WallXData.CompMarker, out Guid cid))
                {
                    try { ComponentStore.Remove(tr, db, cid); } catch { }
                }
                if (k == "column")
                    colCentres.Add(c);
                if (k == "editorial" && stamp != null)
                    stamps.Add(stamp);
                if (k == "room")
                {
                    if (WallXData.TryReadId(ent, WallXData.RoomMarker, out Guid r1)) roomIds.Add(r1);
                    else if (WallXData.TryReadId(ent, WallXData.RoomTagMarker, out Guid r2)) roomIds.Add(r2);
                    else if (WallXData.TryReadId(ent, WallXData.FurnishMarker, out Guid r3)) roomIds.Add(r3);
                }
                if (k == "section" && WallXData.TryReadId(ent, WallXData.SectionMarker, out Guid vId))
                    viewIds.Add(vId);

                ent.UpgradeOpen();
                ent.Erase();
                erased++;
                if (!what.Contains(k))
                    what.Add(k);
            }

            // A section/elevation view is ONE object: touching any of its (often hundreds of)
            // entities takes the whole view — every SectionMarker entity with that id AND the
            // stored record, so the view can't resurrect on the next update_views.
            if (viewIds.Count > 0)
            {
                foreach (ObjectId oid in ids)
                {
                    if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased)
                        continue;
                    if (!WallXData.TryReadId(ent, WallXData.SectionMarker, out Guid g) || !viewIds.Contains(g))
                        continue;
                    ent.UpgradeOpen();
                    ent.Erase();
                    erased++;
                }
                foreach (Guid vid in viewIds)
                    try { SectionStore.Remove(tr, db, vid); } catch { }
            }

            // A room is one object: its record, boundary polyline, name/area tag and floor tile all
            // go together (walls and furniture stay — those have their own kinds).
            if (roomIds.Count > 0)
            {
                foreach (Guid rid in roomIds)
                    try { RoomStore.Remove(tr, db, rid); } catch { }
                foreach (ObjectId oid in ids)
                {
                    if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased)
                        continue;
                    bool mine = (WallXData.TryReadId(ent, WallXData.RoomMarker, out Guid g1) && roomIds.Contains(g1))
                             || (WallXData.TryReadId(ent, WallXData.RoomTagMarker, out Guid g2) && roomIds.Contains(g2))
                             || (WallXData.TryReadId(ent, WallXData.FurnishMarker, out Guid g3) && roomIds.Contains(g3));
                    if (!mine)
                        continue;
                    ent.UpgradeOpen();
                    ent.Erase();
                    erased++;
                }
            }

            // An editorial region is one object: take the rest of every touched stamp with it.
            if (stamps.Count > 0)
            {
                foreach (ObjectId oid in ids)
                {
                    if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased)
                        continue;
                    string? stamp = LspScript.ReadStamp(ent);
                    if (stamp == null || !stamps.Contains(stamp))
                        continue;
                    ent.UpgradeOpen();
                    ent.Erase();
                    erased++;
                }
            }

            // Columns leave their poché hatches behind — sweep them.
            if (colCentres.Count > 0)
            {
                foreach (ObjectId oid in ids)
                {
                    DBObject? o = null;
                    try { o = tr.GetObject(oid, OpenMode.ForRead); } catch { continue; }
                    if (!(o is Hatch h) || h.IsErased
                        || !string.Equals(h.Layer, WallBuilder.HatchLayer, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!TryCentre(h, out Point3d c) || !colCentres.Any(x => x.DistanceTo(c) <= tol))
                        continue;
                    try { h.UpgradeOpen(); h.Erase(); } catch { }
                }
            }

            if (stairGone)
                try { Schedules.Refresh(tr, db); } catch { }
            return erased;
        }

        /// <summary>Erase every column entity (ColMarker XData) whose centre lies within
        /// <paramref name="tol"/> of any point — plus its poché hatch. Caller heals afterwards.</summary>
        private static int EraseColumnsNear(Transaction tr, Database db, List<Point3d> pts, double tol)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var ids = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                ids.Add(oid);

            var centres = new List<Point3d>();
            int erased = 0;
            foreach (ObjectId oid in ids)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent))
                    continue;
                string? marker = null;
                try { marker = WallXData.Marker(ent); } catch { }
                if (marker != WallXData.ColMarker)
                    continue;
                if (!TryCentre(ent, out Point3d c) || !pts.Any(p => p.DistanceTo(c) <= tol))
                    continue;
                ent.UpgradeOpen();
                ent.Erase();
                centres.Add(c);
                erased++;
            }

            if (centres.Count > 0)
            {
                // The solid poché is a separate hatch — drop any sitting on an erased column.
                foreach (ObjectId oid in ids)
                {
                    DBObject? o = null;
                    try { o = tr.GetObject(oid, OpenMode.ForRead); } catch { continue; }
                    if (!(o is Hatch h) || h.IsErased)
                        continue;
                    if (!string.Equals(h.Layer, WallBuilder.HatchLayer, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!TryCentre(h, out Point3d c) || !centres.Any(x => x.DistanceTo(c) <= tol))
                        continue;
                    try { h.UpgradeOpen(); h.Erase(); } catch { }
                }
            }
            return erased;
        }

        private static bool TryCentre(Entity ent, out Point3d centre)
        {
            try
            {
                Extents3d e = ent.GeometricExtents;
                centre = new Point3d((e.MinPoint.X + e.MaxPoint.X) / 2, (e.MinPoint.Y + e.MaxPoint.Y) / 2, 0);
                return true;
            }
            catch
            {
                centre = Point3d.Origin;
                return false;
            }
        }

        private static string DrawGrid(JsonObject a)
        {
            List<double> xs = NumList(a, "xs");
            List<double> ys = NumList(a, "ys");

            if (xs.Count == 0 && ys.Count == 0)
            {
                // Uniform mode.
                int cols = Int(a, "cols", 0), rows = Int(a, "rows", 0);
                double colSp = Num(a, "col_spacing", 0), rowSp = Num(a, "row_spacing", 0);
                if (cols < 1 || rows < 1 || colSp <= 0 || rowSp <= 0)
                    return "error: pass explicit xs/ys line positions, or a full uniform grid " +
                           "(cols/col_spacing/rows/row_spacing)";
                double ox = Num(a, "origin_x", 0), oy = Num(a, "origin_y", 0);
                for (int c = 0; c < cols; c++) xs.Add(ox + c * colSp);
                for (int r = 0; r < rows; r++) ys.Add(oy + r * rowSp);
            }

            // Span fallback for a single-direction grid (e.g. one added vertical line).
            Extents(out double eMinX, out double eMinY, out double eMaxX, out double eMaxY);

            // Stage 13 routing — a grid drawn over a floor xref belongs in the floor FILE.
            var probe = new Point3d(xs.Count > 0 ? xs[0] : eMinX, ys.Count > 0 ? ys[0] : eMinY, 0);
            ProjectEdit.FloorHit? hitOrNull = null;
            Txn.Run((tr, db) => hitOrNull = ProjectEdit.HitTest(tr, db, probe));
            if (hitOrNull != null)
            {
                ProjectEdit.FloorHit hit = hitOrNull;
                List<double> fx = xs.Select(v => v - hit.Offset.X).ToList();
                List<double> fy = ys.Select(v => v - hit.Offset.Y).ToList();
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                    GridBuilder.Draw(t, d, fx, fy, Config.GridBubbleSize,
                        eMinX - hit.Offset.X, eMinY - hit.Offset.Y,
                        eMaxX - hit.Offset.X, eMaxY - hit.Offset.Y));
                return ok
                    ? $"grid drawn into {hit.File}: {xs.Count} vertical + {ys.Count} horizontal line(s); " +
                      "the xref reloads automatically"
                    : $"error: grid creation in {hit.File} failed";
            }

            Txn.Run((tr, db) => GridBuilder.Draw(tr, db, xs, ys, Config.GridBubbleSize, eMinX, eMinY, eMaxX, eMaxY));
            return $"grid drawn: {xs.Count} vertical + {ys.Count} horizontal line(s)";
        }

        private static string DeleteGrid(JsonObject a)
        {
            var min = new Point3d(Math.Min(Num(a, "x1", 0), Num(a, "x2", 0)),
                                  Math.Min(Num(a, "y1", 0), Num(a, "y2", 0)), 0);
            var max = new Point3d(Math.Max(Num(a, "x1", 0), Num(a, "x2", 0)),
                                  Math.Max(Num(a, "y1", 0), Num(a, "y2", 0)), 0);
            if (max.X - min.X < 1 || max.Y - min.Y < 1)
                return "error: give a real window — two opposite corners (x1,y1)-(x2,y2)";

            int erased = 0;
            Txn.Run((tr, db) => erased += EraseGridInBox(tr, db, min, max));

            var centre = new Point3d((min.X + max.X) / 2, (min.Y + max.Y) / 2, 0);
            ProjectEdit.FloorHit? hitOrNull = null;
            Txn.Run((tr, db) => hitOrNull = ProjectEdit.HitTest(tr, db, centre));
            if (hitOrNull != null)
            {
                ProjectEdit.FloorHit hit = hitOrNull;
                int n = 0;
                ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                    n = EraseGridInBox(t, d, min - hit.Offset, max - hit.Offset));
                erased += n;
            }

            return erased > 0
                ? $"{erased} grid entity(ies) deleted from the window"
                : "error: no grid entities (AXIS layer) lie fully inside that window — widen it " +
                  "(remember the number/letter bubbles sit just outside the plan edge)";
        }

        /// <summary>Erase every AXIS-layer entity whose extents lie fully inside the window.</summary>
        private static int EraseGridInBox(Transaction tr, Database db, Point3d min, Point3d max)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var ids = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                ids.Add(oid);

            int erased = 0;
            foreach (ObjectId oid in ids)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent)
                    || !string.Equals(ent.Layer, GridBuilder.AxisLayer, StringComparison.OrdinalIgnoreCase))
                    continue;
                Extents3d e;
                try { e = ent.GeometricExtents; }
                catch { continue; }
                if (e.MinPoint.X < min.X - 1 || e.MaxPoint.X > max.X + 1
                    || e.MinPoint.Y < min.Y - 1 || e.MaxPoint.Y > max.Y + 1)
                    continue;
                ent.UpgradeOpen();
                ent.Erase();
                erased++;
            }
            return erased;
        }

        // ---- sections / elevations ----

        private static string DrawSection(JsonObject a)
        {
            string? wrongFile = ViewsBelongInHost();
            if (wrongFile != null)
                return wrongFile;
            var p1 = new Point3d(Num(a, "x1", 0), Num(a, "y1", 0), 0);
            var p2 = new Point3d(Num(a, "x2", 0), Num(a, "y2", 0), 0);
            if (p1.DistanceTo(p2) < 1.0)
                return "error: the cut line has zero length";
            ViewDir dir = ParseDir(Str(a, "view_direction", "South"));

            Point3d place;
            if (a.ContainsKey("place_x") && a.ContainsKey("place_y"))
                place = new Point3d(Num(a, "place_x", 0), Num(a, "place_y", 0), 0);
            else if (!AutoPlace(out place))
                return "error: no walls found to auto-place the view beside — pass place_x/place_y";

            return SectionCommands.CreateSection(p1, p2, dir, place, out string msg) ? msg : "error: " + msg;
        }

        private static string DrawElevation(JsonObject a)
        {
            string? wrongFile = ViewsBelongInHost();
            if (wrongFile != null)
                return wrongFile;
            string face = Face(Str(a, "face", "South"));
            Point3d inside;
            if (a.ContainsKey("inside_x") && a.ContainsKey("inside_y"))
                inside = new Point3d(Num(a, "inside_x", 0), Num(a, "inside_y", 0), 0);
            else if (!Centre(out inside))
                return "error: no walls found — draw the plan first";

            Point3d place;
            if (a.ContainsKey("place_x") && a.ContainsKey("place_y"))
                place = new Point3d(Num(a, "place_x", 0), Num(a, "place_y", 0), 0);
            else if (!AutoPlace(out place))
                return "error: no walls found to auto-place the view beside — pass place_x/place_y";

            return SectionCommands.CreateElevation(face, inside, place, out string msg) ? msg : "error: " + msg;
        }

        /// <summary>A section/elevation is a WHOLE-BUILDING view and lives in the HOST drawing.
        /// Generated while a project floor file is the active document, the view and its record
        /// land in that floor's DWG — the misplaced-section bug. Detect it by PARSING the sibling
        /// manifests (&lt;host&gt;.ccproj.json) and matching the active file against their exact
        /// member lists. Never substring-match and never assume the host is named "*.dwg": the
        /// old check did both, so an unsaved host (acadiso.dwt — the manifest's own Host field)
        /// was classified as a floor file OF ITS OWN PROJECT and every section/elevation in the
        /// session was refused with advice to switch to a drawing that did not exist.</summary>
        private static string? ViewsBelongInHost()
        {
            try
            {
                Autodesk.AutoCAD.ApplicationServices.Document? doc = AcadApp.DocumentManager.MdiActiveDocument;
                string? path = doc?.Database.Filename;
                if (string.IsNullOrEmpty(path))
                    return null;
                string full = System.IO.Path.GetFullPath(path);
                string? dir = System.IO.Path.GetDirectoryName(full);
                string name = System.IO.Path.GetFileName(full);
                if (dir == null)
                    return null;
                foreach (string mf in System.IO.Directory.GetFiles(dir, "*.ccproj.json"))
                {
                    ProjectManifest? m;
                    try { m = ManifestJson.Parse(System.IO.File.ReadAllText(mf)); }
                    catch { continue; }
                    if (m == null)
                        continue;
                    if (string.Equals(System.IO.Path.GetFileName(m.Host), name,
                                      StringComparison.OrdinalIgnoreCase))
                        continue;   // the active file IS this project's host — correct place
                    bool isFloor = m.Floors.Any(f => string.Equals(
                        System.IO.Path.GetFileName(f.File), name, StringComparison.OrdinalIgnoreCase));
                    if (isFloor)
                        return $"error: the active drawing {name} is a FLOOR file of project " +
                               $"'{m.Project}' — a section/elevation is a whole-building view and " +
                               $"belongs in the HOST ({m.Host}). Switch there first " +
                               $"(switch_drawing name:\"{m.Host}\"), then draw the view.";
                }
            }
            catch { }
            return null;
        }

        /// <summary>Placement clear of the plans AND of every already-stored section/elevation
        /// view: right of the walls, stepping DOWN one view-height per existing view nearby — so
        /// repeated generations never stack on each other.</summary>
        private static bool AutoPlace(out Point3d place)
        {
            if (!Extents(out double minX, out double minY, out double maxX, out double maxY))
            {
                place = Point3d.Origin;
                return false;
            }

            var used = new List<Point3d>();
            try { Txn.Run((tr, db) => { foreach (SectionView v in SectionStore.LoadAll(tr, db)) used.Add(v.Placement); }); }
            catch { }

            double step = Math.Max(maxY - minY + 8000.0, 15000.0);
            var candidate = new Point3d(maxX + Math.Max((maxX - minX) * 0.5, 8000.0), minY, 0);
            int guard = 0;
            while (used.Any(u => Math.Abs(u.X - candidate.X) < step && Math.Abs(u.Y - candidate.Y) < step)
                   && guard++ < 64)
                candidate = new Point3d(candidate.X, candidate.Y - step, 0);

            place = candidate;
            return true;
        }

        private static bool Centre(out Point3d centre)
        {
            if (!Extents(out double minX, out double minY, out double maxX, out double maxY))
            {
                centre = Point3d.Origin;
                return false;
            }
            centre = new Point3d((minX + maxX) / 2, (minY + maxY) / 2, 0);
            return true;
        }

        private static bool Extents(out double minX, out double minY, out double maxX, out double maxY)
        {
            double nx = double.MaxValue, ny = double.MaxValue, xx = double.MinValue, xy = double.MinValue;
            Txn.Run((tr, db) =>
            {
                foreach (List<Point3d> cl in ProjectModel.AllWallCenterlines(tr, db))
                    foreach (Point3d q in cl)
                    {
                        if (q.X < nx) nx = q.X;
                        if (q.X > xx) xx = q.X;
                        if (q.Y < ny) ny = q.Y;
                        if (q.Y > xy) xy = q.Y;
                    }
            });
            minX = nx; minY = ny; maxX = xx; maxY = xy;
            return nx <= xx;
        }

        // ---- openings ----

        private static string PlaceOpening(string family, JsonObject a)
        {
            var pt = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);
            double width = Num(a, "width", family == "door" ? Config.DoorWidth : Config.WindowWidth);
            string typeKey = Str(a, "type", TypeCatalog.Default(family)?.Key ?? "");
            string? typeErr = ValidateType(family, ref typeKey);
            if (typeErr != null)
                return typeErr;

            Guid host = Guid.Empty;
            double posDist = 0;
            bool found = false;
            Txn.Run((tr, db) =>
            {
                WallHealer.EnsureUniqueIdentities(tr, db);
                found = OpeningStore.FindHostWall(tr, db, pt, out Guid h, out double pd, out _, out _);
                if (found) { host = h; posDist = pd; }
            });

            // Stage 13 routing: the pick may be over a floor xref.
            ProjectEdit.FloorHit? hit = null;
            Point3d filePick = Point3d.Origin;
            if (!found)
            {
                Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, pt));
                if (hit != null)
                {
                    filePick = pt - hit.Offset;
                    ProjectEdit.ReadFloor(hit.AbsPath, (t, d) =>
                        found = OpeningStore.FindHostWall(t, d, filePick, out _, out _, out _, out _));
                    if (!found) hit = null;
                }
            }
            if (!found)
                return $"error: no wall found near ({pt.X:0},{pt.Y:0}) to host the {family}";

            if (hit != null)
            {
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                {
                    WallHealer.EnsureUniqueIdentities(t, d);
                    if (!OpeningStore.FindHostWall(t, d, filePick, out Guid h2, out double pd2, out _, out _))
                        throw new InvalidOperationException("the wall was not found in the floor file");
                    OpeningStore.Save(t, d, new OpeningRecord
                    {
                        Id = Guid.NewGuid(),
                        Family = family,
                        TypeKey = typeKey,
                        HostId = h2,
                        PosDist = pd2,
                        Width = width,
                        Hand = 0,
                    });
                    WallHealer.HealAll(t, d);
                });
                return ok
                    ? $"{family} placed in {hit.File}: {typeKey}, width {width:0.#}; the xref reloads automatically"
                    : $"error: {family} placement in {hit.File} failed";
            }

            var rec = new OpeningRecord
            {
                Id = Guid.NewGuid(),
                Family = family,
                TypeKey = typeKey,
                HostId = host,
                PosDist = posDist,
                Width = width,
                Hand = 0,
            };
            Txn.Run((tr, db) => OpeningStore.Save(tr, db, rec));
            WallHealer.Heal();
            WallReactor.Start();
            return $"{family} placed: {typeKey}, width {width:0.#} at ({pt.X:0},{pt.Y:0})";
        }

        private static string EditOpening(JsonObject a, bool delete)
        {
            var pt = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);
            const double tol = 1500.0;

            // Host drawing first.
            OpeningRecord? found = null;
            Txn.Run((tr, db) => found = NearestOpening(tr, db, pt, tol));
            if (found != null)
            {
                OpeningRecord rec = found;
                if (delete)
                {
                    Txn.Run((tr, db) => OpeningStore.Remove(tr, db, rec.Id));
                    WallHealer.Heal();
                    return $"{rec.Family} deleted; wall healed closed";
                }
                string? err = ApplyOpeningEdit(a, rec, out string what);
                if (err != null) return err;
                Txn.Run((tr, db) => OpeningStore.Save(tr, db, rec));
                WallHealer.Heal();
                return $"{rec.Family} updated: {what}";
            }

            // Then the floor file under the point.
            ProjectEdit.FloorHit? hitOrNull = null;
            Txn.Run((tr, db) => hitOrNull = ProjectEdit.HitTest(tr, db, pt));
            if (hitOrNull == null)
                return $"error: no door/window within {tol:0}mm of ({pt.X:0},{pt.Y:0})";
            ProjectEdit.FloorHit hit = hitOrNull;
            Point3d fp = pt - hit.Offset;
            string result = "";
            bool ok2 = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
            {
                OpeningRecord? r2 = NearestOpening(t, d, fp, tol);
                if (r2 == null)
                    throw new InvalidOperationException($"no door/window near that point in {hit.File}");
                if (delete)
                {
                    OpeningStore.Remove(t, d, r2.Id);
                    result = $"{r2.Family} deleted in {hit.File}; wall healed closed";
                }
                else
                {
                    string? err = ApplyOpeningEdit(a, r2, out string what);
                    if (err != null)
                        throw new InvalidOperationException(err.Substring("error: ".Length));
                    OpeningStore.Save(t, d, r2);
                    result = $"{r2.Family} updated in {hit.File}: {what}";
                }
                WallHealer.HealAll(t, d);
            });
            return ok2 ? result + "; the xref reloads automatically" : $"error: edit in {hit.File} failed";
        }

        /// <summary>The opening whose symbol centre is nearest <paramref name="pt"/> within tol.</summary>
        private static OpeningRecord? NearestOpening(Transaction tr, Database db, Point3d pt, double tol)
        {
            OpeningRecord? best = null;
            double bestD = tol;
            foreach (OpeningRecord o in OpeningStore.LoadAll(tr, db))
            {
                WallMaster host = WallBuilder.GetMaster(tr, db, o.HostId);
                if (host == null || !WallBuilder.PointAtDist(host.Centerline, o.PosDist, out Point3d c, out _))
                    continue;
                double d = c.DistanceTo(pt);
                if (d < bestD) { bestD = d; best = o; }
            }
            return best;
        }

        private static string? ApplyOpeningEdit(JsonObject a, OpeningRecord rec, out string what)
        {
            var changes = new List<string>();
            string typeKey = Str(a, "type");
            if (typeKey.Length > 0)
            {
                string? err = ValidateType(rec.Family, ref typeKey);
                if (err != null) { what = ""; return err; }
                rec.TypeKey = typeKey;
                changes.Add("type " + typeKey);
            }
            double w = Num(a, "width", 0);
            if (w > 0) { rec.Width = w; changes.Add($"width {w:0.#}"); }
            if (Bool(a, "flip", false)) { rec.Hand = (rec.Hand + 1) % 4; changes.Add("flipped"); }
            what = changes.Count > 0 ? string.Join(", ", changes) : "no changes requested";
            return changes.Count > 0 ? null : "error: pass type, width and/or flip to change something";
        }

        private static string? ValidateType(string family, ref string typeKey)
        {
            if (typeKey.Length == 0)
                return null;
            string wanted = typeKey;
            var types = TypeCatalog.ForFamily(family).ToList();
            IObjectType? m = types.FirstOrDefault(t => string.Equals(t.Key, wanted, StringComparison.OrdinalIgnoreCase));
            if (m == null)
                return $"error: unknown {family} type '{typeKey}'. Catalog types: " +
                       string.Join(", ", types.Select(t => t.Key));
            typeKey = m.Key;
            return null;
        }

        // ---- rooms / furnishing ----

        /// <summary>detect_rooms: rooms from the wall graph (RoomDetect), routed into the named
        /// floor's FILE when one is given — same Stage-13 discipline as every drawing tool.</summary>
        private static string DetectRooms(JsonObject a)
        {
            string floor = Str(a, "floor");
            if (floor.Length == 0)
                return Txn.Run((tr, db) => RoomDetect.Run(tr, db));

            FloorTarget? t = null;
            string err = "";
            Txn.Run((tr, db) => t = FloorReader.Resolve(tr, db, floor, out err));
            if (t == null)
                return "error: " + err;
            if (t.File.Length == 0)
                return Txn.Run((tr, db) => RoomDetect.Run(tr, db));
            string msg = "";
            bool ok = ProjectEdit.EditFloor(t.AbsPath, (tr, db) => msg = RoomDetect.Run(tr, db));
            return ok
                ? msg + $" — in {t.File}; the xref reloads automatically"
                : $"error: room detection in {t.File} failed";
        }

        private static string CreateRoom(JsonObject a)
        {
            var pt = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);

            // Explicit corners beat detection: deterministic and the only way in when the wall
            // network genuinely doesn't close. The seed/routing point becomes the polygon's
            // centroid so the record and the floor routing stay consistent. Without corners the
            // boundary is the enclosed WALL-GRAPH loop around the point (RoomDetect.FaceAt) —
            // the view TraceBoundary is gone from this path: every failed trace popped AutoCAD's
            // modal "Boundary Definition Error" dialog, twice per attempt with the zoom-retry.
            // Both sources give the room's true shape (a graph loop never dents into door
            // leaves), so the boundary is always used verbatim, no opening rectification.
            List<Point3d> boundary = Pts(a, "corners");
            if (boundary.Count >= 3)
            {
                pt = RoomGeometry.Centroid(boundary);
            }
            else
            {
                // The wall masters live in the floor FILE when the point sits over an xref —
                // route first, walk the graph in the right database, then convert back to host
                // coords so the shared save path below re-offsets exactly once.
                ProjectEdit.FloorHit? fh = null;
                Txn.Run((tr, db) => fh = ProjectEdit.HitTest(tr, db, pt));
                if (fh != null)
                {
                    Point3d fp = pt - fh.Offset;
                    List<Point3d>? fb = null;
                    ProjectEdit.ReadFloor(fh.AbsPath, (t, d) => fb = RoomDetect.FaceAt(t, d, fp));
                    boundary = fb?.Select(p => p + fh.Offset).ToList() ?? new List<Point3d>();
                }
                else
                {
                    List<Point3d>? hb = null;
                    Txn.Run((tr, db) => hb = RoomDetect.FaceAt(tr, db, pt));
                    boundary = hb ?? new List<Point3d>();
                }
                if (boundary.Count < 3)
                    return "error: no enclosed wall loop found around that point — the walls may not " +
                           "close there. Pass corners:[[x,y],…] (the room's boundary polygon, host " +
                           "coords) to create the room explicitly";
            }

            var rec = new RoomRecord
            {
                Id = Guid.NewGuid(),
                Seed = pt,
                Boundary = boundary,
                Type = Str(a, "room_type").ToLowerInvariant(),
                Name = Str(a, "name"),
                TagLoc = RoomGeometry.Centroid(boundary),
                HasTag = false,
            };

            ProjectEdit.FloorHit? hitOrNull = null;
            Txn.Run((tr, db) => hitOrNull = ProjectEdit.HitTest(tr, db, pt));
            if (hitOrNull != null)
            {
                ProjectEdit.FloorHit hit = hitOrNull;
                rec.Seed = pt - hit.Offset;
                List<Point3d> fileB = boundary.Select(p => p - hit.Offset).ToList();
                string? replacedFile = null;
                string? coverErrFile = null;
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                {
                    rec.Boundary = fileB;
                    rec.TagLoc = RoomGeometry.Centroid(rec.Boundary);
                    rec.Doors = RoomBuilder.FindBoundaryDoors(t, d, rec.Boundary);
                    replacedFile = ReplaceCoveredRoom(t, d, rec, out coverErrFile);
                    if (coverErrFile != null)
                        return;
                    RoomStore.Save(t, d, rec);
                    RoomBuilder.Draw(t, d, rec);
                });
                if (coverErrFile != null)
                    return coverErrFile;
                return ok
                    ? $"room '{rec.Name}' ({rec.Type}) created in {hit.File}: {rec.Area / 1.0e6:0.00} m2, " +
                      $"{rec.Doors.Count} boundary opening(s)" +
                      (replacedFile != null ? $" — replaced the existing '{replacedFile}' record in place (no duplicate)" : "")
                    : $"error: room creation in {hit.File} failed";
            }

            string? replaced = null;
            string? coverErr = null;
            Txn.Run((tr, db) =>
            {
                rec.Boundary = boundary;
                rec.TagLoc = RoomGeometry.Centroid(rec.Boundary);
                rec.Doors = RoomBuilder.FindBoundaryDoors(tr, db, rec.Boundary);
                replaced = ReplaceCoveredRoom(tr, db, rec, out coverErr);
                if (coverErr != null)
                    return;
                RoomStore.Save(tr, db, rec);
                RoomBuilder.Draw(tr, db, rec);
            });
            WallReactor.Start();
            if (coverErr != null)
                return coverErr;
            return $"room '{rec.Name}' ({rec.Type}) created: {rec.Area / 1.0e6:0.00} m2, " +
                   $"{rec.Doors.Count} boundary opening(s)" +
                   (replaced != null ? $" — replaced the existing '{replaced}' record in place (no duplicate)" : "");
        }

        /// <summary>FIELD FIX — create_room over a loop that already had a room used to STACK a
        /// second record (a detect_rooms placeholder + its renamed copy at the same spot), and the
        /// point-based delete clean-up then destroyed the REAL rooms too (the field session lost
        /// Living/Kitchen/Toilet twice). When the new boundary covers an existing room's centroid
        /// (or vice versa), REUSE that record's id: RoomStore keys by id and Draw erases the old
        /// graphics, so the create becomes a true in-place rename/retype. Returns the replaced
        /// room's display name, null when this is a genuinely new room.
        /// SECOND FIELD FIX — a boundary that covers SEVERAL rooms is garbage input, never a
        /// replace: the field AI passed the whole 75.6 m² footprint as every room's corners and
        /// the old FirstOrDefault silently renamed a different room each call, round-robin,
        /// until the plan's room structure was destroyed. That now fails closed via
        /// <paramref name="error"/> and nothing is saved.</summary>
        private static string? ReplaceCoveredRoom(Transaction tr, Database db, RoomRecord rec,
            out string? error)
        {
            error = null;
            Point3d newCen = RoomGeometry.Centroid(rec.Boundary);
            List<RoomRecord> covered = RoomStore.LoadAll(tr, db).Where(x => x.Boundary.Count >= 3
                && (RoomGeometry.Contains(x.Boundary, newCen)
                    || RoomGeometry.Contains(rec.Boundary, RoomGeometry.Centroid(x.Boundary)))).ToList();
            if (covered.Count == 0)
                return null;
            if (covered.Count > 1)
            {
                error = $"error: those corners cover {covered.Count} existing rooms (" +
                        string.Join(", ", covered.Select(x =>
                            "'" + (string.IsNullOrWhiteSpace(x.Name) ? "(unnamed)" : x.Name) + "'")) +
                        ") — a room maps to ONE wall loop. Pass the single room's own boundary, or " +
                        "just a seed point [x,y] inside it (the wall graph supplies the exact " +
                        "boundary). Nothing was changed.";
                return null;
            }
            rec.Id = covered[0].Id;
            return string.IsNullOrWhiteSpace(covered[0].Name) ? "(unnamed)" : covered[0].Name;
        }

        private static string TagRoomAreas(JsonObject a)
        {
            if (a.ContainsKey("x") && a.ContainsKey("y"))
            {
                var pt = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);
                double area = 0;
                bool found = false;
                Txn.Run((tr, db) =>
                {
                    RoomRecord? r = RoomStore.LoadAll(tr, db).FirstOrDefault(x => RoomGeometry.Contains(x.Boundary, pt));
                    if (r == null) return;
                    r.HasTag = true;
                    r.TagLoc = RoomGeometry.Centroid(r.Boundary);
                    RoomStore.Save(tr, db, r);
                    RoomBuilder.Draw(tr, db, r);
                    area = r.Area;
                    found = true;
                });
                if (found)
                    return $"area tag added: {area / 1.0e6:0.00} m2";

                ProjectEdit.FloorHit? fhOrNull = null;
                Txn.Run((tr, db) => fhOrNull = ProjectEdit.HitTest(tr, db, pt));
                if (fhOrNull != null)
                {
                    ProjectEdit.FloorHit fh = fhOrNull;
                    Point3d fp = pt - fh.Offset;
                    bool ok = ProjectEdit.EditFloor(fh.AbsPath, (t, d) =>
                    {
                        RoomRecord? r = RoomStore.LoadAll(t, d).FirstOrDefault(x => RoomGeometry.Contains(x.Boundary, fp));
                        if (r == null)
                            throw new InvalidOperationException("no room at that point in " + fh.File);
                        r.HasTag = true;
                        r.TagLoc = RoomGeometry.Centroid(r.Boundary);
                        RoomStore.Save(t, d, r);
                        RoomBuilder.Draw(t, d, r);
                        area = r.Area;
                    });
                    if (ok)
                        return $"area tag added in {fh.File}: {area / 1.0e6:0.00} m2";
                }
                return "error: no room at that point — create one with create_room first";
            }

            // No point → label EVERY room: host drawing + every project floor file.
            int tagged = 0;
            Txn.Run((tr, db) =>
            {
                foreach (RoomRecord r in RoomStore.LoadAll(tr, db))
                {
                    if (r.Boundary.Count < 3)
                        continue;   // a degenerate legacy record can't be tagged (or re-saved)
                    r.HasTag = true;
                    r.TagLoc = RoomGeometry.Centroid(r.Boundary);
                    RoomStore.Save(tr, db, r);
                    RoomBuilder.Draw(tr, db, r);
                    tagged++;
                }
            });
            var files = new List<(string Abs, string File)>();
            Txn.Run((tr, db) =>
            {
                foreach (FloorTarget t in FloorReader.All(tr, db))
                    if (t.File.Length > 0 && t.AbsPath.Length > 0
                        && !files.Any(f => f.Abs.Equals(t.AbsPath, StringComparison.OrdinalIgnoreCase)))
                        files.Add((t.AbsPath, t.File));
            });
            foreach ((string abs, string file) in files)
            {
                int n = 0;
                ProjectEdit.EditFloor(abs, (t, d) =>
                {
                    foreach (RoomRecord r in RoomStore.LoadAll(t, d))
                    {
                        if (r.Boundary.Count < 3)
                            continue;   // a degenerate legacy record can't be tagged (or re-saved)
                        r.HasTag = true;
                        r.TagLoc = RoomGeometry.Centroid(r.Boundary);
                        RoomStore.Save(t, d, r);
                        RoomBuilder.Draw(t, d, r);
                        n++;
                    }
                });
                tagged += n;
            }
            return tagged > 0
                ? $"{tagged} room(s) tagged with name + area"
                : "error: no rooms exist yet — create them with create_room";
        }

        private static string FurnishRoom(JsonObject a)
        {
            var pt = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);
            CarsonTypes.RegisterAll();
            string libNote = "";
            try { libNote = PresetLibrary.AutoImport(AcadApp.DocumentManager.MdiActiveDocument); } catch { }
            try { Txn.Run((tr, db) => PresetStore.ReloadInto(tr, db)); } catch { }

            RoomRecord? room = null;
            Txn.Run((tr, db) => room = RoomStore.LoadAll(tr, db).FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, pt)));

            ProjectEdit.FloorHit? hit = null;
            Point3d filePick = pt;
            if (room == null)
            {
                Txn.Run((tr, db) => hit = ProjectEdit.HitTest(tr, db, pt));
                if (hit != null)
                {
                    filePick = pt - hit.Offset;
                    ProjectEdit.ReadFloor(hit.AbsPath, (t, d) =>
                    {
                        try { PresetStore.ReloadInto(t, d); } catch { }
                        room = RoomStore.LoadAll(t, d).FirstOrDefault(r => RoomGeometry.Contains(r.Boundary, filePick));
                    });
                    if (room == null) hit = null;
                }
            }
            if (room == null)
                return "error: no room at that point — pass HOST coordinates (the same numbers " +
                       "read_drawing/resolve_target report); if the room truly doesn't exist yet, " +
                       "create it with create_room first";
            RoomRecord rm = room;

            string overrideType = Str(a, "room_type").ToLowerInvariant();
            if (overrideType.Length > 0)
                rm.Type = overrideType;
            if (!FurnishingTemplates.Has(rm.Type))
                return $"error: room type '{rm.Type}' has no furnishing template — pass room_type. " +
                       "Templated types: " + string.Join(", ", FurnishingTemplates.RoomTypes);
            FurnishingTemplate tmpl = FurnishingTemplates.For(rm.Type);

            if (overrideType.Length > 0)
            {
                if (hit != null)
                    ProjectEdit.EditFloor(hit.AbsPath, (t, d) => { RoomStore.Save(t, d, rm); RoomBuilder.Draw(t, d, rm); });
                else
                    Txn.Run((tr, db) => { RoomStore.Save(tr, db, rm); RoomBuilder.Draw(tr, db, rm); });
            }

            SolveRequest? req = null;
            var unresolved = new List<string>();
            if (hit != null)
                ProjectEdit.ReadFloor(hit.AbsPath, (t, d) => req = FurnishCommands.BuildRequest(t, d, rm, tmpl, unresolved));
            else
                Txn.Run((tr, db) => req = FurnishCommands.BuildRequest(tr, db, rm, tmpl, unresolved));
            if (req == null || req.Items.Count == 0)
                return "error: the furnishing template has no resolvable components";

            int variant = Math.Abs(Int(a, "variant", 0)) % Math.Max(1, FurnishingSolver.VariantCount);
            SolveResult res = FurnishingSolver.Solve(req, variant);

            // Commit REPLACES the room's previous furnishing (erase + re-place). Count what is
            // being replaced so the result message is honest — re-furnishing an already-furnished
            // room with the same template nets ZERO visible change, which is success, not a no-op
            // failure.
            int replaced = 0;
            if (hit != null)
                ProjectEdit.ReadFloor(hit.AbsPath,
                    (t, d) => replaced = ComponentStore.LoadAll(t, d).Count(c => c.RoomId == rm.Id));
            else
                Txn.Run((tr, db) => replaced = ComponentStore.LoadAll(tr, db).Count(c => c.RoomId == rm.Id));

            if (hit != null)
            {
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) => FurnishCommands.Commit(t, d, rm, tmpl, res));
                if (!ok)
                    return $"error: furnishing commit into {hit.File} failed — nothing drawn";
            }
            else
            {
                Txn.Run((tr, db) => FurnishCommands.Commit(tr, db, rm, tmpl, res));
            }

            var skipped = new List<string>(res.Skipped);
            skipped.AddRange(unresolved.Select(u => u + " (no catalog entry)"));
            return $"furnished {RoomTaxonomy.Display(rm.Type)}: placed {res.Placed.Count} item(s)" +
                   (hit != null ? $" in {hit.File}" : "") +
                   (replaced > 0
                       ? $" — REPLACED the room's {replaced} existing item(s) (furnish_room redraws a " +
                         "furnished room in place; entity counts may not change and that is expected)"
                       : "") +
                   (skipped.Count > 0 ? "; skipped (didn't fit): " + string.Join(", ", skipped) : "") +
                   (libNote.Length > 0 ? "\n" + libNote : "");
        }

        // ---- stairs / structure / hatch / components / annotation ----

        private static string DrawStair(JsonObject a)
        {
            List<Point3d> corners = Pts(a, "corners");
            if (corners.Count == 0)
            {
                // No location given — the engine decides (field rule): a U along an EXTERIOR
                // wall at the deterministic default spot. The model must never invent corners.
                double ah = Num(a, "floor_height", Config.FloorToFloorHeight);
                double aw = Num(a, "width", 1000.0);
                string auto = "";
                WallReactor.Suspend();
                try { Txn.Run((tr, db) => auto = StairCommands.CreateStairAuto(tr, db, ah, aw)); }
                finally { WallReactor.Resume(); }
                return auto;
            }
            if (corners.Count < 2)
                return "error: need at least two corner points — or omit corners entirely to " +
                       "place the default U stair along an exterior wall";
            double h = Num(a, "floor_height", Config.FloorToFloorHeight);
            double w = Num(a, "width", 1000.0);
            int side = Int(a, "side", 0);   // 0 = auto: away from the wall nearest the first corner
            // FIELD RULE — a house stair is a folded U unless the user explicitly asked for
            // another shape. The tool boundary is where "the user didn't mention a shape" is
            // knowable, so the default is applied HERE; direct engine callers (eval, advisor's
            // user-approved ghost footprints) keep the as-given contract by passing no shape.
            string shape = Str(a, "shape");
            if (shape.Length == 0)
                shape = "U";

            // Stage 13 routing — a stair drawn over a floor xref belongs in the floor FILE (its
            // record, block, schedules and sections all live with that floor's walls).
            ProjectEdit.FloorHit? hitOrNull = null;
            Txn.Run((tr, db) => hitOrNull = ProjectEdit.HitTest(tr, db, corners[0]));
            if (hitOrNull != null)
            {
                ProjectEdit.FloorHit hit = hitOrNull;
                List<Point3d> fileCorners = corners.Select(p => p - hit.Offset).ToList();
                string msg = "";
                bool ok = ProjectEdit.EditFloor(hit.AbsPath, (t, d) =>
                    msg = StairCommands.CreateStair(t, d, fileCorners, h, w, side, shape));
                if (!ok)
                    return $"error: stair creation in {hit.File} failed";
                return msg.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                    ? msg
                    : msg + $" — in {hit.File}; the xref reloads automatically";
            }

            string result = "";
            Txn.Run((tr, db) => result = StairCommands.CreateStair(tr, db, corners, h, w, side, shape));
            return result;
        }

        private static string DrawStruct(JsonObject a, bool beam)
        {
            List<Point3d> pts = Pts(a, "points");
            int level = Int(a, "level", 0);
            if (beam)
            {
                if (pts.Count < 2) return "error: a beam needs at least two path points";
                double w = Num(a, "width", 230.0), d = Num(a, "depth", 450.0);
                Txn.Run((tr, db) => StructuralCommands.DrawPath(tr, db, pts, w, d, level, WallXData.BeamMarker, "S-BEAM"));
                return $"beam on level {level}: {w:0}x{d:0}, {pts.Count - 1} span(s)";
            }
            if (pts.Count < 3) return "error: a slab needs at least three boundary points";
            double thk = Num(a, "thickness", StructuralCommands.SlabDefault(level));
            Txn.Run((tr, db) => StructuralCommands.DrawBoundary(tr, db, pts, thk, level, WallXData.SlabMarker, "S-SLAB"));
            return $"slab on level {level}: thickness {thk:0}, {pts.Count}-pt boundary";
        }

        private static string HatchArea(JsonObject a)
        {
            var pt = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);
            string pattern = Str(a, "pattern", "ANSI31").Trim().ToUpperInvariant();
            if (pattern == "CONCRETE") pattern = "AR-CONC";
            double scale = Num(a, "scale", Config.AnnotationScale);
            int color = Hatching.ColorIndexFor(Str(a, "color"));
            string colorNote = color > 0 ? $", colour {Str(a, "color").Trim().ToLowerInvariant()}" : "";

            // 1) EXPLICIT corners — deterministic and view-independent; routed into the floor
            //    file under them like every other drawing tool.
            List<Point3d> corners = Pts(a, "corners");
            if (corners.Count >= 3)
            {
                ProjectEdit.FloorHit? cHitOrNull = null;
                Txn.Run((tr, db) => cHitOrNull = ProjectEdit.HitTest(tr, db, corners[0]));
                int made = 0;
                if (cHitOrNull != null)
                {
                    ProjectEdit.FloorHit cHit = cHitOrNull;
                    List<Point3d> filePts = corners.Select(p => p - cHit.Offset).ToList();
                    ProjectEdit.EditFloor(cHit.AbsPath,
                        (t, d) => made = Hatching.HatchLoop(t, d, filePts, pattern, scale, color));
                    return made > 0
                        ? $"hatched the given {corners.Count}-corner boundary with {pattern}{colorNote} in {cHit.File}"
                        : "error: the hatch could not be built from those corners";
                }
                Txn.Run((tr, db) => made = Hatching.HatchLoop(tr, db, corners, pattern, scale, color));
                return made > 0
                    ? $"hatched the given {corners.Count}-corner boundary with {pattern}{colorNote} on {Hatching.Layer}"
                    : "error: the hatch could not be built from those corners";
            }

            // 2) A ROOM containing the point — its STORED boundary is hatched directly (no screen
            //    tracing, so it works on any floor at any zoom). Host rooms first, then the floor
            //    file under the point.
            int roomMade = 0;
            string roomName = "";
            Txn.Run((tr, db) =>
            {
                RoomRecord? r = RoomStore.LoadAll(tr, db).FirstOrDefault(x => RoomGeometry.Contains(x.Boundary, pt));
                if (r == null)
                    return;
                roomMade = Hatching.HatchLoop(tr, db, r.Boundary, pattern, scale, color);
                roomName = string.IsNullOrEmpty(r.Name) ? RoomTaxonomy.Display(r.Type) : r.Name;
            });
            if (roomMade > 0)
                return $"hatched room '{roomName}' with {pattern}{colorNote} on {Hatching.Layer}";

            ProjectEdit.FloorHit? fhOrNull = null;
            Txn.Run((tr, db) => fhOrNull = ProjectEdit.HitTest(tr, db, pt));
            if (fhOrNull != null)
            {
                ProjectEdit.FloorHit fh = fhOrNull;
                Point3d fp = pt - fh.Offset;
                ProjectEdit.EditFloor(fh.AbsPath, (t, d) =>
                {
                    RoomRecord? r = RoomStore.LoadAll(t, d).FirstOrDefault(x => RoomGeometry.Contains(x.Boundary, fp));
                    if (r == null)
                        return;
                    roomMade = Hatching.HatchLoop(t, d, r.Boundary, pattern, scale, color);
                    roomName = string.IsNullOrEmpty(r.Name) ? RoomTaxonomy.Display(r.Type) : r.Name;
                });
                if (roomMade > 0)
                    return $"hatched room '{roomName}' with {pattern}{colorNote} in {fh.File}";
            }

            // 3) Fallback — the enclosed WALL-GRAPH loop around the point, floor-routed like the
            //    room path above. This replaces the on-screen TraceBoundary retry: every failed
            //    trace popped AutoCAD's modal "Boundary Definition Error" dialog (twice with the
            //    zoom-retry), which the field user hit repeatedly while the agent worked.
            if (fhOrNull != null)
            {
                ProjectEdit.FloorHit fh = fhOrNull;
                Point3d fp = pt - fh.Offset;
                int made = 0;
                ProjectEdit.EditFloor(fh.AbsPath, (t, d) =>
                {
                    List<Point3d>? loop = RoomDetect.FaceAt(t, d, fp);
                    if (loop != null)
                        made = Hatching.HatchLoop(t, d, loop, pattern, scale, color);
                });
                if (made > 0)
                    return $"hatched the enclosed wall loop with {pattern}{colorNote} in {fh.File}";
            }
            else
            {
                int made = 0;
                Txn.Run((tr, db) =>
                {
                    List<Point3d>? loop = RoomDetect.FaceAt(tr, db, pt);
                    if (loop != null)
                        made = Hatching.HatchLoop(tr, db, loop, pattern, scale, color);
                });
                if (made > 0)
                    return $"hatched the enclosed wall loop with {pattern}{colorNote} at scale {scale:0.#} " +
                           $"on {Hatching.Layer}";
            }
            return $"error: ({pt.X:0},{pt.Y:0}) is not inside a room and the walls enclose no loop " +
                   "around it — pass corners:[[x,y],…] to hatch an explicit polygon, or " +
                   "create_room first and hatch the room";
        }

        private static string PlaceComponent(JsonObject a)
        {
            CarsonTypes.RegisterAll();
            try { Txn.Run((tr, db) => PresetStore.ReloadInto(tr, db)); } catch { }

            string role = Str(a, "role");
            IComponentType type = PresetRouting.Resolve(role);
            if (type == null)
                return $"error: no component for role '{role}'. Known roles: " +
                       string.Join(", ", PresetRouting.AllRoles());

            var rec = new ComponentRecord
            {
                Id = Guid.NewGuid(),
                Family = type.Family,
                TypeKey = type.Key,
                Position = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0),
                Rotation = Num(a, "rotation", 0) * Math.PI / 180.0,
                Layer = type.FurnitureLayer,
            };
            Txn.Run((tr, db) =>
            {
                ComponentStore.Save(tr, db, rec);
                ComponentBuilder.Draw(tr, db, rec);
            });
            return $"placed {type.Display} ({type.Footprint.Width:0}x{type.Footprint.Depth:0}) at " +
                   $"({rec.Position.X:0},{rec.Position.Y:0}) on {type.FurnitureLayer}";
        }

        private static string AddDimension(JsonObject a)
        {
            var p1 = new Point3d(Num(a, "x1", 0), Num(a, "y1", 0), 0);
            var p2 = new Point3d(Num(a, "x2", 0), Num(a, "y2", 0), 0);
            var loc = new Point3d(Num(a, "loc_x", 0), Num(a, "loc_y", 0), 0);
            if (p1.DistanceTo(p2) < 1.0)
                return "error: the two extension points coincide";
            Txn.Run((tr, db) =>
            {
                Annotation.ApplyDimVars(db);
                LayerStandards.EnsureLayer(tr, db, "A-DIMS");
                Annotation.AddAligned(tr, db, p1, p2, loc);
            });
            return $"dimension added: {p1.DistanceTo(p2):0} mm";
        }

        private static string AddTag(JsonObject a)
        {
            var pt = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);
            string text = Str(a, "text");
            if (text.Length == 0)
                return "error: tag text required";
            double off = Math.Max(15.0 * Config.AnnotationScale, 800.0);
            var land = a.ContainsKey("land_x") && a.ContainsKey("land_y")
                ? new Point3d(Num(a, "land_x", 0), Num(a, "land_y", 0), 0)
                : pt + new Vector3d(off, off, 0);
            Txn.Run((tr, db) => Annotation.AddTag(tr, db, pt, land, text));
            return $"tag '{text}' added at ({pt.X:0},{pt.Y:0})";
        }

        private static string UpdateViews()
        {
            SectionReactor.Start();
            int n = SectionReactor.Regenerate(force: true);
            return n > 0
                ? $"{n} section/elevation view(s) rebuilt"
                : "no section/elevation views stored yet — draw one with draw_section or draw_elevation";
        }

        // ---- LISP-editorial fallback (Stage 18) ----

        private static string ReadLspScript(JsonObject a)
        {
            try
            {
                (FloorTarget t, string abs) = LspEditor.ResolveFloor(Str(a, "floor"));
                LspDoc doc = LspEditor.ExportFor(t, abs);
                return doc.Index() +
                       $"(canonical script written to {doc.LspPath}; coordinates inside are FILE coords" +
                       (t.Shift.Length > 1 ? $" — host = file + ({t.Shift.X:0},{t.Shift.Y:0})" : "") + ")";
            }
            catch (InvalidOperationException ex) { return "error: " + ex.Message; }
        }

        private static string ReadLspRegion(JsonObject a)
        {
            try
            {
                (FloorTarget t, string abs) = LspEditor.ResolveFloor(Str(a, "floor"));
                LspDoc doc = LspEditor.ExportFor(t, abs);

                var picked = new List<LspBlock>();
                string id = Str(a, "block_id");
                if (id.Length > 0)
                {
                    LspBlock? b = doc.Find(id);
                    if (b == null)
                        return $"error: no block '{id}' in this floor's script.\n" + doc.Index();
                    picked.Add(b);
                }
                else if (a.ContainsKey("near_x") && a.ContainsKey("near_y"))
                {
                    var filePt = new Point3d(Num(a, "near_x", 0), Num(a, "near_y", 0), 0) - t.Shift;
                    picked = doc.Blocks.Where(b => !b.ReadOnly && b.HasAnchor)
                        .OrderBy(b => b.Anchor.DistanceTo(filePt)).Take(3).ToList();
                    if (picked.Count == 0)
                        return "error: this floor's script has no editable blocks";
                }
                else
                {
                    return "error: pass block_id, or near_x/near_y to find the blocks around a point";
                }

                var sb = new System.Text.StringBuilder();
                foreach (LspBlock b in picked)
                {
                    sb.AppendLine($";;#begin {b.Id} — {b.Label} (lines {b.StartLine}-{b.EndLine}" +
                                  (b.HasAnchor ? $", anchor host ({b.Anchor.X + t.Shift.X:0},{b.Anchor.Y + t.Shift.Y:0})" : "") + ")");
                    sb.AppendLine(b.BodyText);
                    sb.AppendLine($";;#end {b.Id}");
                }
                sb.AppendLine("Coordinates are FILE coords" +
                              (t.Shift.Length > 1 ? $" (host = file + ({t.Shift.X:0},{t.Shift.Y:0}))" : "") +
                              ". Emit SEARCH/REPLACE against this exact text; show the user the diff, then " +
                              "apply_lsp_edit with confirm=true.");
                return sb.ToString();
            }
            catch (InvalidOperationException ex) { return "error: " + ex.Message; }
        }

        private static string ApplyLspEdit(JsonObject a)
        {
            if (!Bool(a, "confirm", false))
                return "error: apply_lsp_edit is gated — show the user the exact SEARCH/REPLACE diff and what " +
                       "it changes, and pass confirm=true only after they explicitly approve.";
            string blockId = Str(a, "block_id");
            string diff = Str(a, "diff");
            if (blockId.Length == 0 || diff.Length == 0)
                return "error: block_id and diff are required";
            try { return LspEditor.Apply(Str(a, "floor"), blockId, diff); }
            catch (InvalidOperationException ex) { return "error: " + ex.Message; }
        }

        // ---- schema + argument helpers ----

        private static JsonObject Def(string name, string desc, JsonObject props, params string[] required)
        {
            var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
            if (required.Length > 0)
                schema["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray());
            return new JsonObject { ["name"] = name, ["description"] = desc, ["input_schema"] = schema };
        }

        private static JsonObject Props(params (string N, string T, string D)[] props)
        {
            var o = new JsonObject();
            foreach ((string n, string t, string d) in props)
                o[n] = new JsonObject { ["type"] = t, ["description"] = d };
            return o;
        }

        private static JsonObject PropsWithPoints(string pointsName, string pointsDesc,
            params (string N, string T, string D)[] rest)
        {
            JsonObject o = Props(rest);
            return AddPointsProp(o, pointsName, pointsDesc);
        }

        /// <summary>Add a second (or third…) [[x,y],…] points-array property to an existing schema —
        /// for tools like edit_wall that need one point array to IDENTIFY a target and another to
        /// give its new geometry.</summary>
        private static JsonObject AddPointsProp(JsonObject o, string pointsName, string pointsDesc)
        {
            o[pointsName] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "number" },
                    ["minItems"] = 2,
                },
                ["description"] = pointsDesc,
            };
            return o;
        }

        // ---- staged-ingest tools: the review loop the agent runs on the candidate session.
        // Session-only except ingest_build — the drawing database is never touched before it. ----

        /// <summary>ask_user — the structured question channel (field ask: "like Claude"): the
        /// question renders in the palette with clickable option buttons and an attention chime;
        /// the click comes back as the user's next message. Pure UI — nothing in the drawing.</summary>
        private static string AskUser(JsonObject a)
        {
            string q = Str(a, "question").Trim();
            List<string> opts = Str(a, "options").Split('|').Select(s => s.Trim())
                .Where(s => s.Length > 0).Distinct().Take(4).ToList();
            if (q.Length == 0 || opts.Count < 2)
                return "error: pass question plus 2-4 options separated by '|' (e.g. options:\"Yes|No\")";
            AgentPalette.ShowAskOptions(q, opts);
            return "the question is on screen with its option buttons — END your turn now with one " +
                   "short sentence pointing at it; the user's choice arrives as the next message. " +
                   "Do not list the options again in prose.";
        }

        /// <summary>create_drawing — the "give Glenley the file system" field ask: make the work
        /// folder if missing, create a FRESH dwg there and switch to it, so a session that began
        /// in some general drawing moves into a proper project file. Fail closed: an existing
        /// file is never overwritten (switch_drawing opens it instead).
        /// The document-manager work lives in a separate NON-INLINED method: JIT-compiling those
        /// UI-assembly tokens inside accoreconsole KILLS the process before the headless gate can
        /// run (the eval died with zero output) — the gate must sit in a method that never
        /// references them.</summary>
        private static string CreateDrawing(JsonObject a)
        {
            if (CarsonApp.Headless)
                return "error: create_drawing needs interactive AutoCAD (it opens a new drawing tab)";
            return CreateDrawingUi(a);
        }

        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string CreateDrawingUi(JsonObject a)
        {
            string folder = Str(a, "folder").Trim();
            string name = Str(a, "name").Trim();
            if (folder.Length == 0 || name.Length == 0)
                return "error: pass folder (absolute path — created if missing) and name (the new " +
                       ".dwg file name)";
            if (!name.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
                name += ".dwg";
            string path;
            try
            {
                System.IO.Directory.CreateDirectory(folder);
                path = System.IO.Path.Combine(folder, name);
            }
            catch (System.Exception ex)
            {
                return "error: could not create the folder: " + ex.Message;
            }
            if (System.IO.File.Exists(path))
                return $"error: {path} already exists and is never overwritten — use switch_drawing " +
                       $"name:\"{name}\" to open and work in it";
            try
            {
                using (var db = new Database(true, true))
                    db.SaveAs(path, DwgVersion.Current);
                Autodesk.AutoCAD.ApplicationServices.Document doc =
                    Autodesk.AutoCAD.ApplicationServices.DocumentCollectionExtension.Open(
                        AcadApp.DocumentManager, path, false);
                AcadApp.DocumentManager.MdiActiveDocument = doc;
            }
            catch (System.Exception ex)
            {
                return "error: the drawing could not be created/opened: " + ex.Message;
            }
            return $"created {path} and switched to it — this tab is now the ACTIVE drawing; all " +
                   "further work lands here";
        }

        /// <summary>switch_drawing — activate an open tab by file-name fragment, or open an
        /// existing .dwg path in a new tab (field ask: Glenley can change tabs on request).
        /// Ambiguity and misses fail closed, always listing the open tabs. Split like
        /// create_drawing: the tab work JITs only when interactive (headless JIT of the
        /// document-manager tokens kills accoreconsole).</summary>
        private static string SwitchDrawing(JsonObject a)
        {
            if (CarsonApp.Headless)
                return "error: switch_drawing needs interactive AutoCAD (it changes the active tab)";
            return SwitchDrawingUi(a);
        }

        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string SwitchDrawingUi(JsonObject a)
        {
            string name = Str(a, "name").Trim();
            Autodesk.AutoCAD.ApplicationServices.DocumentCollection dm = AcadApp.DocumentManager;
            var open = new List<Autodesk.AutoCAD.ApplicationServices.Document>();
            foreach (Autodesk.AutoCAD.ApplicationServices.Document d in dm)
                open.Add(d);
            string tabs = string.Join(", ", open.Select(d => System.IO.Path.GetFileName(d.Name)));
            if (name.Length == 0)
                return "error: pass name — a fragment of an open tab's file name, or a full .dwg " +
                       "path to open. Open tabs: " + tabs;
            List<Autodesk.AutoCAD.ApplicationServices.Document> hits = open
                .Where(d => System.IO.Path.GetFileName(d.Name)
                    .IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            if (hits.Count == 1)
            {
                dm.MdiActiveDocument = hits[0];
                return $"switched to {System.IO.Path.GetFileName(hits[0].Name)} — it is now the " +
                       "ACTIVE drawing; all further work lands here";
            }
            if (hits.Count > 1)
                return "error: several open tabs match '" + name + "': " +
                       string.Join(", ", hits.Select(d => System.IO.Path.GetFileName(d.Name))) +
                       " — pass a longer fragment";
            if (System.IO.File.Exists(name)
                && name.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    Autodesk.AutoCAD.ApplicationServices.Document doc =
                        Autodesk.AutoCAD.ApplicationServices.DocumentCollectionExtension.Open(
                            dm, name, false);
                    dm.MdiActiveDocument = doc;
                    return $"opened {System.IO.Path.GetFileName(name)} in a new tab — it is now " +
                           "the ACTIVE drawing";
                }
                catch (System.Exception ex)
                {
                    return "error: could not open " + name + ": " + ex.Message;
                }
            }
            return "error: no open tab matches '" + name + "' and it is not an existing .dwg path. " +
                   "Open tabs: " + tabs;
        }

        /// <summary>export_sheets — the "make it print-ready" field ask: wrap the SheetSet engine
        /// (cover + plan sheets + schedules in a NEW dwg; the drawing is untouched). Interactive
        /// AutoCAD additionally opens the result in a background tab so the user can review and
        /// plot; the ACTIVE drawing does not change — later tools keep acting on the plan.</summary>
        private static string ExportSheets(JsonObject a)
        {
            var opts = new SheetOptions
            {
                FileName = Str(a, "file"),
                Paper = Str(a, "paper", "A1"),
                Scale = Num(a, "scale", 0),
                Project = Str(a, "project"),
                Client = Str(a, "client"),
                DrawnBy = Str(a, "drawn_by"),
            };
            if (opts.Scale < 0 || (opts.Scale > 0 && opts.Scale < 1))
                return "error: scale is the 1:N denominator — pass e.g. scale:100 for 1:100, or " +
                       "omit it to auto-fit";
            string report;
            try { report = SheetSet.Generate(opts); }
            catch (InvalidOperationException ex) { return ex.Message; }
            if (!CarsonApp.Headless)
                report += OpenSheetTab(report);
            return report;
        }

        /// <summary>Document-manager work in a NON-INLINED method, same reason as create_drawing:
        /// JIT-compiling UI-assembly tokens inside accoreconsole kills the process before any
        /// headless gate can run.</summary>
        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string OpenSheetTab(string report)
        {
            // The engine's report leads with "sheet set created: <path> — …"; recover the path.
            int at = report.IndexOf(": ", StringComparison.Ordinal);
            int end = report.IndexOf(" — ", StringComparison.Ordinal);
            if (at < 0 || end <= at)
                return "";
            string path = report.Substring(at + 2, end - at - 2).Trim();
            int paren = path.IndexOf(" (", StringComparison.Ordinal);
            if (paren > 0)
                path = path.Substring(0, paren);
            if (!System.IO.File.Exists(path))
                return "";
            try
            {
                foreach (Autodesk.AutoCAD.ApplicationServices.Document d in AcadApp.DocumentManager)
                    if (string.Equals(d.Name, path, StringComparison.OrdinalIgnoreCase))
                        return ". The sheet file is already open in a tab — switch to it to review";
                Autodesk.AutoCAD.ApplicationServices.DocumentCollectionExtension.Open(
                    AcadApp.DocumentManager, path, false);
                return ". Opened in a background tab — switch to it to review and plot (the ACTIVE " +
                       "drawing is unchanged)";
            }
            catch { return ""; }
        }

        private static string IngestReview(JsonObject a)
        {
            CandidateModel m = IngestSession.Current;
            if (m == null)
                return "error: no ingest session — stage one first (ingest_image_plan, or the user " +
                       "runs CCINGEST/CCTRACE/CCADOPT)";
            string action = Str(a, "action", "list").ToLowerInvariant();

            if (action == "list")
                return m.Listing();

            if (action == "accept_all")
            {
                int n = 0;
                foreach (Candidate p in m.Items)
                    if (p.Status == CandidateStatus.Pending) { p.Status = CandidateStatus.Accepted; n++; }
                IngestOverlay.Show(m);
                return $"{n} pending candidate(s) accepted — " + IngestTail(m);
            }

            string label = Str(a, "label");
            Candidate c = m.Find(label);
            if (c == null)
                return $"error: no staged candidate '{label}' — use the labels from ingest_review " +
                       "action=list (W=wall, O=opening, R=room, C=column, S=stair, F=furniture + number)";

            switch (action)
            {
                case "accept":
                    c.Status = CandidateStatus.Accepted;
                    break;
                case "reject":
                    c.Status = CandidateStatus.Rejected;
                    break;
                case "fix":
                    var changes = new List<string>();
                    double wmm = Num(a, "width_mm", 0);
                    if (wmm > 0)
                    {
                        double src = m.Cal.FromMm(wmm);
                        if (c.Kind == CandidateKind.Column) c.SizeA = c.SizeB = src;
                        else c.Width = src;
                        changes.Add($"width {wmm:0} mm");
                    }
                    string nm = Str(a, "name");
                    if (nm.Length > 0 && c.Kind == CandidateKind.Room) { c.Name = nm; changes.Add($"name '{nm}'"); }
                    string rt = Str(a, "room_type");
                    if (rt.Length > 0 && c.Kind == CandidateKind.Room) { c.RoomType = rt; changes.Add($"type {rt}"); }
                    string fam = Str(a, "family").ToLowerInvariant();
                    if (fam.Length > 0 && c.Kind == CandidateKind.Opening)
                    {
                        if (fam != "door" && fam != "window")
                            return "error: family must be door or window";
                        c.Family = fam;
                        changes.Add(fam);
                    }
                    if (changes.Count == 0)
                        return "error: fix needs width_mm, name, room_type or family — pass what to change";
                    c.Note = (c.Note + " · fixed by the assistant: " + string.Join(", ", changes)).TrimStart(' ', '·');
                    break;
                default:
                    return "error: action must be list, accept, reject, accept_all or fix";
            }
            IngestOverlay.Show(m);
            return $"{c.Label} [{c.Status}] {c.Describe(m.Cal.Factor)}\n" + IngestTail(m);
        }

        private static string IngestStage(JsonObject a)
        {
            CandidateModel m = IngestSession.Current;
            if (m == null)
                return "error: no ingest session to stage into — run ingest_image_plan (or the user " +
                       "runs CCINGEST/CCTRACE/CCADOPT) first";
            string kind = Str(a, "kind").ToLowerInvariant();
            List<Point3d> pts = Pts(a, "points");
            Candidate c;
            switch (kind)
            {
                case "wall":
                    if (pts.Count < 2)
                        return "error: a wall needs points:[[x,y],[x,y],…] — its centerline in host mm";
                    c = m.Add(CandidateKind.Wall);
                    c.Path = pts;
                    c.Role = Str(a, "role", "INT-WALLS").ToUpperInvariant() == "EXT-WALLS" ? "EXT-WALLS" : "INT-WALLS";
                    c.Width = m.Cal.FromMm(Num(a, "width_mm", c.Role == "EXT-WALLS" ? 230 : 115));
                    break;
                case "room":
                    if (pts.Count < 3)
                        return "error: a room needs points:[[x,y],…] — its boundary polygon (≥3 corners, host mm)";
                    c = m.Add(CandidateKind.Room);
                    c.Path = pts;
                    c.Center = RoomGeometry.Centroid(pts);
                    c.Name = Str(a, "name");
                    c.RoomType = Str(a, "room_type");
                    break;
                case "opening":
                    if (!a.ContainsKey("x") || !a.ContainsKey("y"))
                        return "error: an opening needs x/y — its centre on the host wall (host mm)";
                    c = m.Add(CandidateKind.Opening);
                    c.Center = new Point3d(Num(a, "x", 0), Num(a, "y", 0), 0);
                    c.Family = Str(a, "family", "door").ToLowerInvariant() == "window" ? "window" : "door";
                    c.Width = m.Cal.FromMm(Num(a, "width_mm", 900));
                    string tk = Str(a, "type_key").Trim().ToLowerInvariant();
                    if (tk.Length > 0)
                    {
                        if (!TypeCatalog.ForFamily(c.Family).Any(t => t.Key == tk))
                            return $"error: unknown {c.Family} type '{tk}' — known: " +
                                   string.Join(", ", TypeCatalog.ForFamily(c.Family).Select(t => t.Key));
                        c.TypeKey = tk;
                    }
                    break;
                default:
                    return "error: kind must be wall, room or opening";
            }
            c.Confidence = 1.0;
            c.Status = CandidateStatus.Accepted;
            c.Note = "staged by the assistant from the chat";
            IngestOverlay.Show(m);
            return $"staged {c.Label} [{c.Status}] {c.Describe(m.Cal.Factor)}\n" + IngestTail(m);
        }

        /// <summary>generate_layout — the Stage-29 design engine's tool face: brief → program →
        /// solved plan → staged candidates. Creates the staging session itself (unlike
        /// ingest_stage, which appends to one); the review/build tools then work unchanged. Every
        /// engine refusal (bad brief, too-small footprint) surfaces verbatim — the teaching lives
        /// in the engine's own errors.</summary>
        private static string GenerateLayout(JsonObject a)
        {
            CandidateModel existing = IngestSession.Current;
            bool unbuilt = existing != null && existing.Items.Any(c =>
                c.Status != CandidateStatus.Rejected && c.BuiltId == Guid.Empty);
            if (unbuilt && !Bool(a, "replace", false))
                return "error: a staging session with UNBUILT candidates is already open " +
                       $"({existing!.SourceDesc}) — finish it (ingest_review / ingest_build) or pass " +
                       "replace=true to discard it and stage the new layout instead";

            var brief = new ResidentialBrief
            {
                Bhk = (int)Num(a, "bhk", 0),
                WidthMm = Num(a, "width_mm", 0),
                DepthMm = Num(a, "depth_mm", 0),
                Toilets = (int)Num(a, "toilets", 0),
                Entrance = (Str(a, "entrance", "S").Trim().ToUpperInvariant() + "S")[0],
            };
            foreach (string x in Str(a, "extras").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                brief.Extras.Add(x.Trim());
            if (brief.Bhk < 1)
                return "error: pass bhk 1..4 — the bedroom count including the master ('2BHK' = bhk:2); " +
                       "add width_mm/depth_mm when the user gave a footprint, omit both to derive one";
            if ((brief.WidthMm > 0) != (brief.DepthMm > 0))
                return "error: pass width_mm AND depth_mm together (the overall envelope), or omit both " +
                       "to derive a footprint from the program";

            try
            {
                // The user's remembered block library upgrades the furnishing (kitchen counter
                // runs, prettier fixtures) — load it BEFORE solving so the solver places with
                // the presets' real footprints, not the procedural ones it would then swap.
                CarsonTypes.RegisterAll();
                string libNote = "";
                try { libNote = PresetLibrary.AutoImport(AcadApp.DocumentManager.MdiActiveDocument); } catch { }
                try { Txn.Run((tr, db) => PresetStore.ReloadInto(tr, db)); } catch { }

                List<ProgramRow> program = ResidentialProgram.Synthesize(brief);
                double w = brief.WidthMm, d = brief.DepthMm;
                if (w <= 0 || d <= 0)
                    (w, d) = ResidentialProgram.DeriveFootprint(program, LayoutSolver.ExtWallMm);
                List<KbRule> kb;
                List<KbAdjacency> adj;
                try { kb = RulesKb.LoadFrom(RulesKb.KbPath(), out _); } catch { kb = new List<KbRule>(); }
                try { adj = RulesKb.LoadAdjacencyFrom(RulesKb.KbPath(), out _); } catch { adj = new List<KbAdjacency>(); }

                int variant = Math.Abs((int)Num(a, "variant", 0)) % 6;
                LayoutPlan plan = LayoutSolver.Solve(program, w, d, brief.Entrance,
                    Num(a, "base_x", 0), Num(a, "base_y", 0), kb, adj, variant);
                CandidateModel m = LayoutSolver.ToCandidates(plan,
                    $"generated layout — {brief.Bhk}BHK, {w:0}x{d:0} mm envelope, entrance {brief.Entrance}" +
                    (variant > 0 ? $", variant {variant}" : ""),
                    includeStair: brief.Extras.Contains("stair"));
                IngestSession.Current = m;
                IngestOverlay.Show(m);
                return (libNote.Length > 0 ? libNote + "\n" : "") + m.Listing() +
                       "\nNOTHING is built yet — the ghosts show the solved layout (rooms are staged too, " +
                       "detect_rooms is NOT needed). Walk the user through the rooms and sizes above, adjust " +
                       "with ingest_review/ingest_stage if asked, and ONLY after their explicit go-ahead call " +
                       "ingest_build confirm=true. After building, run critique_plan and fix any FAIL " +
                       "findings before presenting." +
                       $"\nThis is arrangement variant {variant} of 6 — if the user wants a DIFFERENT " +
                       $"arrangement of the same brief, call generate_layout again with replace=true and " +
                       $"variant:{(variant + 1) % 6} (each variant is deterministic, never a reshuffle of " +
                       "the same one).";
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
        }

        /// <summary>copy_objects — Stage 33. The field failure: asked to "shift the plan to the
        /// ground floor", the assistant re-generated the layout over the drawing and the user's
        /// kept furniture doubled. Copy = faithful reconstruction of the windowed CC model via
        /// <see cref="PlanCopy"/> (source and target each resolved through the Stage-13 floor
        /// routing); the source is never deleted here — that stays a user-confirmed
        /// delete_objects call.</summary>
        private static string CopyObjects(JsonObject a)
        {
            List<Point3d> corners = Pts(a, "corners");
            if (corners.Count < 2)
                return "error: pass corners:[[x0,y0],[x1,y1]] — two opposite corners (host coords) of " +
                       "the window around the part to copy";
            var min = new Point3d(corners.Min(p => p.X), corners.Min(p => p.Y), 0);
            var max = new Point3d(corners.Max(p => p.X), corners.Max(p => p.Y), 0);
            if (max.X - min.X < 100 || max.Y - min.Y < 100)
                return "error: the corners window is degenerate — give the two OPPOSITE corners of the " +
                       "area to copy";

            string to = Str(a, "to").Trim();
            bool toHost = to.Length == 0 || to.Equals("host", StringComparison.OrdinalIgnoreCase);
            double destX = Num(a, "dest_x", double.NaN), destY = Num(a, "dest_y", double.NaN);
            bool hasDest = !double.IsNaN(destX) && !double.IsNaN(destY);

            // SOURCE: the window may sit over a floor xref — route into that file (Stage 13).
            ProjectEdit.FloorHit? srcHit = null;
            Txn.Run((tr, db) => srcHit = ProjectEdit.HitTest(tr, db,
                new Point3d((min.X + max.X) / 2, (min.Y + max.Y) / 2, 0)));
            Vector3d srcOff = srcHit?.Offset ?? new Vector3d(0, 0, 0);

            // TARGET: ''/'host' = this drawing; anything else = a manifest floor by name/file/level.
            string? targetAbs = null;
            string targetLabel = "this drawing";
            var targetOff = new Vector3d(0, 0, 0);
            if (!toHost)
            {
                string? err = null;
                Txn.Run((tr, db) =>
                {
                    ProjectManifest? man = null;
                    try { man = ProjectModel.Load(tr, db); } catch { }
                    FloorEntry? fl = man?.Floors.FirstOrDefault(x =>
                        (x.Name ?? "").IndexOf(to, StringComparison.OrdinalIgnoreCase) >= 0
                        || (x.File ?? "").IndexOf(to, StringComparison.OrdinalIgnoreCase) >= 0
                        || ("L" + x.Level).Equals(to, StringComparison.OrdinalIgnoreCase));
                    if (fl == null)
                    {
                        err = $"error: no project floor matches '{to}'" +
                              (man != null && man.Floors.Count > 0
                                  ? " — floors: " + string.Join(", ", man.Floors.Select(x => $"{x.Name} ({x.File})"))
                                  : " — this drawing has no project manifest (setup_project first), or " +
                                    "omit 'to' to copy within this drawing");
                        return;
                    }
                    string? abs = ProjectModel.Resolve(db, fl.File);
                    if (abs == null)
                    {
                        err = $"error: floor file '{fl.File}' cannot be resolved on disk — CCSYNC the project";
                        return;
                    }
                    targetAbs = abs;
                    targetLabel = $"{fl.Name} ({fl.File})";
                    targetOff = new Vector3d(fl.Insert.X, fl.Insert.Y, 0);
                });
                if (err != null)
                    return err;
            }

            // Host display coords in, FILE coords on each side: shift by the xref insertions.
            Point3d destHost = hasDest ? new Point3d(destX, destY, 0) : min;
            var delta = new Vector3d(
                destHost.X - targetOff.X - (min.X - srcOff.X),
                destHost.Y - targetOff.Y - (min.Y - srcOff.Y), 0);
            bool sameDb = string.Equals(srcHit?.AbsPath ?? "", targetAbs ?? "",
                StringComparison.OrdinalIgnoreCase);
            if (sameDb && delta.Length < 1.0)
                return "error: that would copy the part onto itself — pass dest_x/dest_y (where the " +
                       "copied window's min corner should land) or a different 'to' floor";

            PlanCopy.Snippet? snip = null;
            Point3d smin = min - srcOff, smax = max - srcOff;
            if (srcHit != null)
                ProjectEdit.ReadFloor(srcHit.AbsPath, (t, d) => snip = PlanCopy.Gather(t, d, smin, smax));
            else
                Txn.Run((tr, db) => snip = PlanCopy.Gather(tr, db, smin, smax));
            if (snip == null || snip.IsEmpty)
                return "error: nothing to copy in that window — it holds no CC walls/rooms/furniture " +
                       "(raw non-Glenley entities are not copied; adopt them first, or rebuild with the " +
                       "drawing tools)";
            PlanCopy.Snippet snippet = snip;

            string built = "";
            WallReactor.Suspend();
            try
            {
                if (targetAbs != null)
                {
                    bool ok = ProjectEdit.EditFloor(targetAbs, (t, d) => built = PlanCopy.Build(t, d, snippet, delta));
                    if (!ok)
                        return $"error: writing into {targetLabel} failed (file locked by an in-place " +
                               "edit?) — try again";
                }
                else
                {
                    Txn.Run((tr, db) => built = PlanCopy.Build(tr, db, snippet, delta));
                }
            }
            finally
            {
                WallReactor.Resume();
            }
            WallReactor.Start();
            return $"copied into {targetLabel}: {built}\nsource untouched — if the user wants it MOVED, " +
                   "get their explicit go-ahead and then remove the originals with delete_objects";
        }

        private static string IngestBuild(JsonObject a)
        {
            CandidateModel m = IngestSession.Current;
            if (m == null)
                return "error: no ingest session — nothing to build";
            if (!Bool(a, "confirm", false))
                return "error: confirmation required — show the user the staged set (ingest_review " +
                       "action=list), get their explicit go-ahead, then call again with confirm=true";
            int n = IngestBuilder.Plan(m).Count;
            if (n == 0)
                return "error: no ACCEPTED candidates to build — accept them first (ingest_review " +
                       "action=accept / accept_all)";
            // The remembered preset library must be in THIS drawing before components draw —
            // otherwise a learned kitchen/fixture would build as a bare footprint placeholder.
            try { PresetLibrary.AutoImport(AcadApp.DocumentManager.MdiActiveDocument); } catch { }
            // The executor already checkpointed this turn before its first mutating tool, so the
            // whole AI change (staging fixes + build) restores as one unit.
            string built = IngestBuilder.Build(m, takeCheckpoint: false);
            // Stage 29: a generated layout gets its deterministic quality gate appended in-band —
            // the same mechanism the SELF-TEST uses, no executor heuristics.
            if (m.SourceDesc.StartsWith("generated layout", StringComparison.OrdinalIgnoreCase))
                built += "\nQUALITY GATE: run critique_plan now and fix any FAIL findings before " +
                         "presenting the design to the user.";
            return built;
        }

        private static string IngestTail(CandidateModel m)
            => $"{m.CountOf(CandidateStatus.Accepted)} accepted · {m.CountOf(CandidateStatus.Pending)} " +
               $"pending · {m.CountOf(CandidateStatus.Rejected)} rejected; ingest_build (confirm=true, " +
               "after the user's explicit go-ahead) materializes the accepted set";

        private static JsonObject PropsWith2Arrays((string N, string D) arr1, (string N, string D) arr2,
            params (string N, string T, string D)[] rest)
        {
            JsonObject o = Props(rest);
            foreach ((string n, string desc) in new[] { arr1, arr2 })
                o[n] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "number" },
                    ["description"] = desc,
                };
            return o;
        }

        private static List<double> NumList(JsonObject o, string key)
        {
            var list = new List<double>();
            if (o[key] is JsonArray arr)
                foreach (JsonNode? n in arr)
                    if (n != null)
                        list.Add(Val(n));
            return list;
        }

        private static List<Point3d> Pts(JsonObject o, string key)
        {
            var list = new List<Point3d>();
            if (o[key] is JsonArray arr)
                foreach (JsonNode? n in arr)
                    if (n is JsonArray p && p.Count >= 2)
                        list.Add(new Point3d(Val(p[0]), Val(p[1]), 0));
            return list;
        }

        private static double Val(JsonNode? n)
        {
            if (n == null) return 0;
            try { return n.GetValue<double>(); }
            catch
            {
                return double.TryParse(n.ToString(), System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0;
            }
        }

        private static double Num(JsonObject o, string key, double def)
            => o.TryGetPropertyValue(key, out JsonNode? n) && n != null ? Val(n) : def;

        private static int Int(JsonObject o, string key, int def)
            => o.TryGetPropertyValue(key, out JsonNode? n) && n != null ? (int)Math.Round(Val(n)) : def;

        private static bool Bool(JsonObject o, string key, bool def)
        {
            if (!o.TryGetPropertyValue(key, out JsonNode? n) || n == null)
                return def;
            try { return n.GetValue<bool>(); }
            catch { return string.Equals(n.ToString(), "true", StringComparison.OrdinalIgnoreCase); }
        }

        private static string Str(JsonObject o, string key, string def = "")
        {
            if (!o.TryGetPropertyValue(key, out JsonNode? n) || n == null)
                return def;
            try { return n.GetValue<string>()?.Trim() ?? def; }
            catch { return n.ToString().Trim(); }
        }

        private static ViewDir ParseDir(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "north": case "n": return ViewDir.North;
                case "east": case "e": return ViewDir.East;
                case "west": case "w": return ViewDir.West;
                default: return ViewDir.South;
            }
        }

        private static string Face(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "north": case "n": return "North";
                case "east": case "e": return "East";
                case "west": case "w": return "West";
                default: return "South";
            }
        }
    }
}
