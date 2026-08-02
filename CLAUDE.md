# Glenley Core — project memory for AI assistants

Glenley Core is an AutoCAD 2024 plugin (C#, .NET Framework 4.8, x64, SDK-style csproj) for
architectural drafting, built in numbered **stages** toward an "AI Controller / Cursor for
AutoCAD". The stage map lives in `ai-controller.md` (§1–§10) and `plan-ingestion.md` (Stages
21–24). The old reference repo is `c:\dev\carson_1\AutoCadAI`.

Read this whole file before touching code. The skills in `.claude/skills/` describe the
recurring workflows (implementing a stage, fixing field-test bugs, extending the eval,
adding AI tools, adding ingest modalities) — invoke the one that matches the task.

## Non-negotiable working rules

1. **Root-cause fixes only.** When the user reports a misbehaviour (usually as a chat-palette
   transcript), every symptom must be traced to a deterministic **tool/engine** defect and fixed
   there. Changing only the LLM system prompt is FORBIDDEN as a fix — the user has explicitly
   rejected prompt-only patches ("don't just change things in internal prompt, make adequate
   changes on tool development too"). Prompt guidance may *accompany* an engine fix.
2. **Never auto-commit.** Commit only when the user explicitly asks, or when a stage prompt
   names a commit message (that counts as explicit — use the exact message it gives).
3. **Fail closed, never fabricate.** Unknown tool → refuse. Ambiguous target → ask. Garbage
   input → throw. Never invent geometry, never guess a target, never silently drop source
   entities (flag them for review instead). This is asserted by the eval suite.
4. **Everything user-confirmed.** Mutations go through dry-run preview (ghost transients) and
   the Apply/Reject or review flow before building. Ingestion: faithful reconstruction, never
   "improve" a layout, never delete the source.
5. **A stage ends with STOP.** Implement exactly the stage's scope (respect its Non-goals),
   commit with its exact message, report, and stop — never begin the next stage unprompted.
6. **Zero warnings.** The build must stay at 0 warnings. The headless eval must stay GREEN —
   run it before claiming any stage or fix is done.

## Build & test loop

```powershell
dotnet build src\CarsonCore\CarsonCore.csproj -v q     # must end 0 Warnings / 0 Errors
.\eval\run-eval.ps1                                     # headless accoreconsole; exit 0 = GREEN
```

- The shell is **Windows PowerShell 5.1**: no `&&` / `||`, no ternary. Chain with `;` or `if ($?)`.
- `git commit -m "..."` breaks on embedded quotes/multiline — **always** write the message to a
  file and use `git commit -F <file>`.
- The post-build copy to `load\` is skipped (not failed) while AutoCAD holds the DLL lock; the
  user must **restart AutoCAD + NETLOAD** to pick up a new build. Say so in your report.
- Distribution: `deploy\make-bundle.ps1` builds Release and packs the AutoCAD autoloader bundle
  (`deploy\out\GlenleyCore-<version>.zip`, manifest from `deploy\PackageContents.template.xml`);
  `deploy\Core.ps1` installs it to `%APPDATA%\Autodesk\ApplicationPlugins`. A machine uses
  EITHER the bundle OR NETLOAD, never both (duplicate command names abort registration).
- Bump `<Version>` in `src\CarsonCore\CarsonCore.csproj` once per stage (0.<stage>.0), and
  verify the eval log's `Glenley Core loaded vX.Y.Z` line matches — a stale version means the
  runner loaded an old DLL.
- The eval runner copies a blank template, NETLOADs `load\CarsonCore.dll` into
  **accoreconsole**, runs `CCEVAL`, and greps the `CCEVAL RESULT: PASS n/n` verdict.

## Architecture map (where things live, one line each)

Everything is `namespace CarsonCore` (flat, one assembly — `internal` is freely usable).

**Core model** (`src/CarsonCore/`)
- `Txn.cs` — `Txn.Run((tr, db) => …)`: doc-lock + transaction + commit. Use it for ALL db work.
- Walls: the **centerline polyline is the editable master** (`WallXData` AXIS XData: id, role,
  width). `WallBuilder.CreateAxis(tr, db, pts, width, role, fill)` creates one; the double-line
  faces are DERIVED — `WallHealer.HealAll(tr, db)` regenerates everything (union, junction
  cleanup, column de-clash, opening cuts). `WallReactor` re-heals on edit; call
  `WallReactor.Suspend()` / `Resume()` around batch writes, then heal once.
- Roles are the layer names: `"EXT-WALLS"` (200 default) / `"INT-WALLS"` (150). All units mm.
- Openings: `OpeningStore.FindHostWall(tr, db, pt, out hostId, out posDist, out _, out _)` then
  `OpeningStore.Save(tr, db, new OpeningRecord { Id, Family("door"/"window"), TypeKey
  (TypeCatalog.Default(family)?.Key), HostId, PosDist, Width, Hand })`, then heal.
- Rooms (Stage 9): `RoomRecord` + `RoomStore` (NOD); `RoomBuilder.Detect(ed, seed)` traces from
  walls (**view-dependent** — see pitfalls), `RectifyAtOpenings`, `FindBoundaryDoors`, `Draw`.
- Columns: `ColumnCommands.PlaceColumn(tr, db, centre, a, b, round, poche)`.
- Furniture: `PresetRouting.Resolve(role)` → `IComponentType` → `ComponentRecord` +
  `ComponentStore.Save` + `ComponentBuilder.Draw`. Layer comes from `type.FurnitureLayer`.
  **Local-frame contract (Stage 32): +Y = the piece's BACK** (headboard/cistern/tap side);
  wall rules rotate edge-angle+π and stand 1 mm off the wall — draw new symbols to this.
  Learned presets auto-import from the `CCLIBIMPORT`-remembered library (`PresetLibrary`,
  interactive only — never headless); `PresetBlockType.RotDeg` is the persisted facing fix
  (`CCPRESETROT`). Layout dims soft-snap to the 0.5 m grid (nearest, ≤200 mm, living exempt).
- Persistence pattern: NOD `DBDictionary` + `Xrecord` keyed by `Guid.ToString("N")` — copy
  `RoomStore` when adding a store. Entity↔record link via `WallXData` markers.
- `LayerStandards.EnsureLayer` is creation-only (never recolors); `Config.cs` holds mm defaults.
- Stage 13 project model: host DWG + xref-per-floor. `ProjectEdit.HitTest(tr, db, pt)` →
  `FloorHit{File, AbsPath, Offset}`; write into a floor file via `ProjectEdit.EditFloor(abs,
  (t, d) => …)`; read via `ReadFloor`. Tools must route picks over xrefs this way.

**AI shell** (`src/CarsonCore/Ai/`)
- `AgentPalette` (WebView2 chat) → `Executor` (agentic loop, checkpoint before first mutating
  tool, SELF-TEST gate) → `ToolRegistry` (typed tools ONLY — **no free-draw tools, ever**; the
  eval enforces this) → engines above.
- `TargetFinder.Resolve` → `ResolvedIntent` (points/question/confidence) — the dry-run contract.
- `LspEditor` — SEARCH/REPLACE diffs over an entmake-only dialect; idempotent; confirm-gated.
- `Checkpoints.Take(label)` / `RestoreLast()` — file snapshots + host handle sets.
- `DryRunHighlight` — transient ghost markers (the pattern for any overlay).

**Gateway** (`server/CarsonGateway/`, net8.0 + Docker — the ship path's backend)
- The plugin's LLM traffic routes through here when `CARSON_GATEWAY_URL` is set (env or HKCU
  `GatewayUrl`); unset = direct Anthropic (dev). `LlmClient.SendAsync` is the single switch
  point; the gateway relays Anthropic SSE verbatim so the client parser never changes.
- Client identity is Google Sign-In (`Ai/GoogleAuth.cs`, loopback PKCE, tokens in
  `%LOCALAPPDATA%\CarsonCore\google-auth.json`); the server verifies against GOOGLE_CLIENT_ID only
  — no email/domain allowlist (removed by request); the real gate is Google's OAuth consent
  screen (Test-users list in Testing mode, or Workspace membership if set to Internal — see
  `server/README.md`). Upstream is CARSON_UPSTREAM=subscription (Claude Code creds
  mounted at /claude, dev only) or =api (ANTHROPIC_API_KEY, launch). Every request is logged:
  SQLite summary + full JSONL bodies under server/data/. Runbook: `server/README.md`.
- Admin dashboard (`GET /admin`, `AdminPage.cs`) shows every user's request history — summary
  cards, per-user rollup, filterable recent-requests table. Gated separately from chat (which has
  no allowlist): `/admin/api/*` and `/v1/requests` check the signed-in email against
  `ADMIN_EMAILS` (`AdminAuth.cs`) — everyone else gets 403 even with a valid Google sign-in.
  Sign-in bridges the plugin's own Google session into the browser rather than a token
  paste or a second OAuth client: `CCADMIN` (`Ai/AgentCommands.cs`) POSTs its id_token to
  `/admin/session/mint`, opens the browser at the returned one-time `/admin/enter?code=`
  (`AdminSession.cs` — single-use, IP-bound, ~2 min), which sets an HttpOnly session cookie.
- Plugin auto-update: the gateway serves an update feed (`/v1/update/latest` + `/download`,
  `UpdateFeed.cs`) fed by dropping `deploy\make-bundle.ps1`'s zip into `<data>/updates/`;
  the palette checks once per session and offers an UPDATE bar, `CCUPDATE` is the command-line
  twin, and `Ai/UpdateChecker.cs` does the sha256-verified bundle swap (locked DLLs rename to
  `*.ccold`; the new build loads at the next AutoCAD start). Bundle installs only — NETLOAD
  dev builds refuse.
- The gateway is a separate dotnet project — build it with
  `dotnet build server\CarsonGateway\CarsonGateway.csproj` when touching it; the client build
  and the eval do not cover it.

**Ingestion** (`src/CarsonCore/Ingest/`, Stages 21–23)
- Pipeline: `SourceShape` (pure snapshot; `SourceShape.From(tr, ent)` returns null for
  Glenley-tagged entities) → `IngestClassifier.Classify(shapes, cal, modalityRules)` (modality
  rules run BEFORE the shared core rules; consume what you claim) → `CandidateModel`
  (staging only; `Candidate` = kind/confidence/status/source back-refs) → `IngestOverlay.Show`
  (ghosts; rejected = invisible) → `CCINGESTREVIEW` → `IngestBuilder.Build` (checkpoint →
  walls → columns → openings → ONE `HealAll` → rooms → furniture → **verify pass that re-reads
  the drawing**). `Calibration` = mm per source unit, persisted in the NOD.
- Stage 22 `SingleLineNetworkRule` — centerline graph: split at crossings/T-touches, snap
  nodes, **bridge collinear gaps** (gap = opening, wall stays continuous), planar faces (interior
  CCW positive / outer negative), collinear same-role chains through T-junctions, dimension
  thickness-override (50–600 mm) + length **verification notes**, loops → rooms inset by half
  wall width, labels inside loops name rooms.
- Stage 23 `ImagePlan` — vision LLM only VECTORIZES (strict JSON, pixel coords); `PxMap`
  (y-flip, mm/px); reuses the network rule; `ImagePointsRule` dedupes AI openings against
  bridged gaps. The image flow always normalizes the drawing to real mm (factor 1).

## AutoCAD API pitfalls (each of these cost real debugging time)

- **Duplicate command names** abort registration silently (`eDuplicateKey`) — every command
  after the collision vanishes. `CarsonApp.SelfCheck` reports at NETLOAD; keep names unique.
- **Headless (accoreconsole)**: the interactive subsystems (reactors, watcher, RefEditFlow,
  SwapUi) MUST be skipped — one of them dies as an *uncatchable StackOverflow* at NETLOAD.
  Gate anything interactive on `CarsonApp.Headless`. accoreconsole also **lingers after
  `_.QUIT`** (the runner kills it and judges by the log) and writes UTF-16 output.
- `Editor.TraceBoundary` (and anything view-based) only sees what is **on screen** — use stored
  boundaries/explicit corners first, or a zoom-retry, and never rely on it headless.
- `Polyline` is ambiguous between `DatabaseServices` and `GraphicsInterface` (CS0104) when both
  namespaces are imported — fully qualify. Same trap family: `Document`, `List<>` (CS0246 —
  qualify or add usings).
- Transients (`TransientManager`) for all previews — never database-resident, always wrapped in
  try/catch so a missing graphics pipeline (headless) is a no-op.
- Prompts (`GetPoint`, `GetKeywords`, dialogs) hang headless — guard commands with
  `CarsonApp.Headless` defaults.
- Blocking on async LLM calls from a command: wrap in `Task.Run(...).GetAwaiter().GetResult()`
  so awaits don't capture AutoCAD's context (deadlock).
- `(string Key, string Val)[]` + `FirstOrDefault` returns a default tuple — check `.Type == null`,
  not `!= default`.
- COPY duplicates XData GUIDs — `WallHealer.EnsureUniqueIdentities(tr, db)` before relying on ids.

## Code conventions

- Match the existing comment style: XML doc summaries that state the **domain rationale and
  constraints** ("why", not "what"), written for the next maintainer. No changelog comments.
- Design new logic as **pure functions over plain data** wherever possible (see `SourceShape`,
  `SingleLineNetworkRule`, `ImagePlan.Parse`) — that is what makes it headless-eval-testable.
  Database access stays in thin command/builder shims.
- Tool/command error messages must **teach the correct next call** (e.g. "Pass corners:[[x,y],…]
  (the room's boundary polygon, host coords) to create the room explicitly").
- Every stage: README gets (a) command-table rows, (b) a stage section with a Test paragraph,
  (c) layout-tree entries; csproj version bumps; eval gains cases proving the acceptance
  criteria headlessly.
- Sample/test geometry goes in ONE shared coordinate table (`SingleLineSample`, `ImageSample`)
  used by both the interactive `CC…TEST` command and the eval — so they can never drift apart.
- Eval build cases place geometry at far offsets (Stage 21 at x≈20000, Stage 22 at x≈40000,
  Stage 24 at x≈60000, edit_wall at x≈15000/80000, Stage 26 at x≈100000, Stage 28 at x≈120000,
  detect_rooms at x≈140000, stair-site guard at x≈160000, wall-graph rooms + stair-form rules
  + room-store integrity at x≈180000–190500, delete_objects kind=wall at x≈190600–196600,
  room-follow wall-shift at x≈200000–208000, schedule delete round-trip at x≈210000,
  nearest-wall delete at x≈215000–221000, generated-layout build at x≈222000–232000,
  furniture-follow wall-shift at x≈240000–246000, furniture-duplicate guard at
  x≈250000–255500, copy_objects at x≈256000–266000, layout-stair build at
  x≈270000–281000; next free
  slot x≈290000) so they coexist with the
  synthetic model in one throwaway drawing. Cases needing a CLEAN plan (e.g. the stair default
  placement) use a side `new Database` instead of an offset.

## Reference docs in the repo

`ai-controller.md` (stage map §1–§10) · `plan-ingestion.md` (Stages 21–24 principles) ·
`sections-and-elevations.md`, `stair-section-math.md`, `section-issues-rootcause.md` (section
engine) · `floor-plan-and-doors.md`, `type-catalog-and-swap.md`, `room-types-and-furnishing.md`
(plan engines) · `README.md` (per-stage user documentation — keep it current).
