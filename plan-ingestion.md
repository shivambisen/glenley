# Cross-cutting — Plan Ingestion (single-line / image / existing DWG → CC model)  [Phase 5]

Users rarely start from CC objects. They bring one of three things, and Carson must **cater** all of
them — convert them into CC smart objects (walls, rooms, openings, columns, furniture) so sections,
furnishing, and AI editing work on them:

1. **Single-line plan** — centerlines + dimensions + text labels.
2. **Image / photo / scan** of a plan (raster), often with dimensions + labels.
3. **Pre-existing DWG** made in vanilla CAD — arbitrary lines/blocks/layers, **not** CC smart objects.

Shared by all Phase-5 stages (21–24). Read first.

> **Principles.** (a) **Faithful reconstruction, not redesign** — ingestion reproduces what the user
> provided; it does not "improve" the layout. (b) **Understand before act** — interpret → show a
> **dry-run overlay** → user confirms/fixes → then build. Never silently fabricate or drop geometry.

---

## 1. The shared pipeline (all three modalities converge here)
1. **Source:** attach the input (DWG geometry / raster image / single-line entities).
2. **Calibrate** scale + units — pick two points + a real distance, or read a dimension. Mandatory
   for images; also for unknown-unit DWGs.
3. **Interpret → candidate model:** detect walls, openings, rooms, columns, text/labels, dims.
4. **Classify** (§2): which lines are walls, which blocks/symbols are doors/windows/columns/furniture.
5. **Dry-run preview:** overlay the candidate CC objects as a **ghost** on the source, with
   per-element **confidence**; user accepts / rejects / fixes (per-element or bulk). Checkpoint first.
6. **Build:** materialize confirmed candidates as CC objects — walls (CC wall model), hosted
   openings, rooms (Stage 9), columns, furniture (Type Catalog / learned presets). Map source layers
   → `LayerStandards`.
7. **Reconcile / repair:** run reactive-wall cleanup (Stage 3), room detection (Stage 9), verify;
   **flag anything unclassified** for the user (never drop it).

## 2. The classifier (shared, name-independent)
Classification is **layer ⊕ shape ⊕ text + geometry heuristics** (not block name), AI-assisted for
ambiguous cases, always confirmable in the dry-run:
- **Walls:** parallel-line pairs at a consistent offset → `wall(centerline, width)`; or single lines
  → wall centerlines (single-line mode).
- **Openings:** gaps in walls / door-swing arcs / window symbols / blocks on door-window layers.
- **Columns:** filled squares/circles (often at junctions) / blocks on column layers.
- **Furniture/fixtures:** blocks/symbols → Type Catalog roles (reuse the learned-preset role map).
- **Text:** room names + dimensions associated to the nearest room/wall.

## 3. AI usage
Image interpretation and ambiguous classification use the **Phase-4 vision LLM**; scale and geometry
are deterministic; **everything is confirmed in the dry-run**. Faithful reconstruction, not design.
The ingestion commands also register as CC tools, so the executor (Stage 17) can invoke them from
NL ("import this plan image").

## 4. Modalities → stages
- **21** foundation: calibration + candidate→dry-run→build→verify pipeline + classifier.
- **22** single-line plan → CC.
- **23** image / photo → CC (AI vision).
- **24** adopt existing non-Carson DWG → CC.
