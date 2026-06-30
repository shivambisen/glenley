# Building Section (`CCSECTION`) — architecture review & root‑cause report

> Analysis only — no code changed yet. This explains **why** the current renderer translates,
> stretches and duplicates geometry, so the rewrite fixes the architecture instead of the symptoms.

Files in scope:
- `src/CarsonCore/SectionCommands.cs` — the `CCSECTION` command (input: cut line, view dir, placement).
- `src/CarsonCore/SectionGenerator.cs` — the slicer/renderer (**where every problem lives**).
- `src/CarsonCore/BuildingModel.cs` — `Level`s (FFL/height/slab/`PlanOrigin`) + plan↔building transforms.
- `src/CarsonCore/SectionData.cs` — the stored `SectionView`; defines `VisibilityMode {Cut, Visible, Hidden}`.

---

## TL;DR — the one root cause

The generator is **not** an object→plane intersection. It is a set of **per‑type loops**, each making
its own ad‑hoc decision, with **no shared notion of a section plane, of view depth, or of which storey
an object belongs to.** Every defect below is a direct consequence of three missing abstractions:

1. **No section‑plane / depth model.** The "cut" is a finite 2‑D segment `cutA→cutB`; "along" is a 1‑D
   projection onto it (`Along(p) = (p−cutA)·u`). There is **no half‑space, no perpendicular depth, no
   view frustum.** "Beyond vs hidden" is decided only by *which side of the infinite line* a centroid
   sits on (`FacesToward`, `SectionGenerator.cs:454`). Nothing is ever culled for being out of view.

2. **No level ownership.** Walls, columns, beams, openings and stairs carry **no level field** (confirmed
   across `OpeningData.cs`, `WallBuilder.cs`, the structural markers, `StairData.cs`). Yet
   `SliceLevel` runs the **entire global object set through every `Level`** and draws each object at that
   level's FFL (`SectionGenerator.cs:61‑66`, `73‑183`). → systematic **duplication**.

3. **Fabrication instead of derivation.** Slabs are invented from the cut width; the stair is rebuilt
   from a *developed* (unrolled) elevation and pasted at the wrong coordinate; "beyond" members are drawn
   at full projected length. Real object geometry (slab boundaries, true sliced extents) is ignored.

The renderer should become **object‑based**: collect each object once → classify it against the plane
(`CUT / VISIBLE / HIDDEN / OUT‑OF‑VIEW`) → render by *(type × mode)* from the object's **own** geometry.
`SectionData.VisibilityMode` already names three of those states but **is never used** — no code path
assigns or switches on it. The architecture was started and abandoned.

---

## The four required "why"s

### 1. Why the stair shifts sideways

Path: `SliceLevel` (`:164‑179`) → `DrawStair` (`:414‑420`) → `DrawFolded` (`:426‑450`).

- `DrawStair` calls `StairPath.Folded(Point3d.Origin, …)` — the stair is built in its **own local
  *developed* coordinate system**: `x = 0` at the start of flight 1, growing along the *unrolled* flight
  run. This is the **standalone `CCSTAIRSEC` member drawing**, not a planar cut in building space.
- It is then pinned at `along0 = Along(hitp)` (`:178`) — the 1‑D distance from `cutA` to where the cut
  line happens to cross the stair **centerline** — and every point is emitted as
  `SP(along0 + b.Pts.X, ffl + b.Pts.Y)` (`:433`).

Two independent errors stack:
- **(a) Wrong origin.** The developed origin (flight‑1 start) is glued to the *cut‑intersection*
  distance. The cut can cross the stair anywhere, so the whole drawing is offset by an arbitrary amount
  that has nothing to do with the stair's plan position.
- **(b) Wrong axis & scale.** The developed X‑length is the **sum of the flight runs (unrolled)**, which
  is not equal to the stair footprint **projected onto the cut axis**. So even the extent disagrees with
  the walls around it.

**Root cause:** a *developed member elevation* is being treated as if its local coordinates were the
section's along‑axis. That is a category error — `Folded` output cannot be "placed at an along‑distance"
coherently. The generator never asks the only correct question: *where does this stair sit along the
cut, in plan?*

### 2. Why beams become wall length

Path: `SliceLevel` beam loop (`:124‑133`), `AlongSpan` (`:380`), `SegIntersectPoint` (`FurnishGeometry.cs:112`).

- `SegIntersectPoint` is a **bounded segment∩segment** test that returns `false` for parallel/collinear
  segments (`:117`). A beam running **along** the wall being sectioned is parallel to (or collinear with)
  the cut, so it is **never classified as cut**.
- It therefore falls into the BEYOND branch: `BeyondBox(AlongSpan(path, Along, w), …)`. `AlongSpan`
  projects the **whole** beam centerline onto the cut axis and pads by half‑width → a **full‑length**
  elevation box. The beam is drawn at its entire projected run (= "wall length"), not its cross‑section.
- There are only **two beam states**: a width‑`w` point‑poché at a single hit (`:129`), or a full‑length
  beyond box. There is **no concept of "the portion the plane actually passes through."**

**Root cause:** missing "sliced‑extent" concept + a cut test that misses members parallel to the plane.

### 3. Why doors appear without visibility tests

Path: beyond‑openings loop (`:148‑158`) → `DrawBeyondOpening` (`:363‑374`).

- The loop iterates `OpeningStore.LoadAll` — **every opening in the model** — and unconditionally draws
  each one not already cut: `Visible→solid`, `Hidden→dashed`. The user's required **`else → nothing`**
  branch **does not exist**.
- `FacesToward` (`:454`) only tests **which side** of the *infinite* cut line the centre is on. There is
  **no perpendicular‑distance gate, no view‑depth limit, no field‑of‑view test.** A door metres away from
  the cut still projects onto the axis (`Along(cv)`) and is drawn. Far‑side doors are drawn **dashed**
  rather than culled.
- Openings have **no level**, so the same door is redrawn at **every** FFL.

**Root cause:** there is no visibility classifier. "Beyond" silently means "draw as elevation," for the
whole model, at every level.

### 4. Why slab projections are incorrect

Path: `SlabBand` (`:218‑222`), callers at `:182` and `:191` (`DrawShell`).

- A slab is synthesized as a rectangle from **`x = 0` to `x = len`** — the **entire section width** — at
  the level's FFL, using the level's nominal `SlabThickness`. The **modeled `SLAB` objects exist**
  (`WallXData.SlabMarker = "SLAB"`) but are **never read** by the generator.
- So every slab is a band the full length of the cut. Cantilevers, partial slabs, openings/voids and the
  true slab edges are all replaced by a section‑spanning rectangle → "stretched to wall extents,"
  cantilever lost.

**Root cause:** slab geometry is **fabricated from the cut length** instead of derived from the slab
object — the clearest violation of "do not fabricate geometry."

---

## How this maps to "translated / stretched / duplicated"

| Symptom | Mechanism in code |
|---|---|
| **Translated** | Stair developed origin pinned to `Along(hitp)` not its plan X (`:178`, `:433`); per‑level cut re‑basing by `PlanOrigin` is fine, but objects aren't filtered to the level. |
| **Stretched** | `AlongSpan` (full projected footprint) for every "beyond" member (`:380`); `SlabBand(0, len, …)` slabs at cut width (`:182`,`:218`). |
| **Duplicated** | No level ownership → the whole object set is processed in **every** `SliceLevel` and drawn at each FFL (`:61‑66`); an object a given level's cut doesn't cross becomes a beyond‑elevation on that level. |
| **Fabricated** | Slabs invented from `len`; stair rebuilt from a developed elevation; openings with no host‑in‑view drawn anyway. |

---

## Target architecture (for the rewrite)

A single **object‑based** pipeline, exactly as requested:

```
collect all model objects ONCE (with their level / Z‑band)
for each object:
    mode = Classify(object, plane)        // CUT | VISIBLE | HIDDEN | OUT_OF_VIEW(skip)
    extent = sliced/true extent from the object's OWN geometry   // never len, never AlongSpan-full
    Render(object.Type, mode, extent)
```

- **Plane model:** a real cut with an `along` axis **and** a perpendicular `depth` axis + a view depth, so
  classification is `CUT` (straddles the plane within wall/member thickness), `VISIBLE` (in front, within
  view), `HIDDEN` (behind / beyond view → dashed *only if* in the drawn band), else **skipped**.
- **Walls = cut regions:** build the solid cut region, **subtract door/window openings**, then hatch
  (boolean once, as `HatchConcrete` already attempts — keep that).
- **Beam / Column / Slab CUT → hatch** the **actual** sliced cross‑section; **Slab from `SLAB` objects**,
  not a band. Columns terminate exactly on slab/beam Z (no floating).
- **Door/Window:** `CUT → section void`; `VISIBLE → elevation`; else **nothing**. No placeholders.
- **Stair:** ask the `CCSTAIRSEC` engine for the section **entities**, insert at the stair's **true
  along‑position from the stair object**, **no offset / centre / stretch / rebuild** (issue #1 & #8).

### Decision the rewrite hinges on
The biggest fork is **level ownership**. Today nothing ties an object to a storey, so the generator fakes
it by re‑projecting everything per level. Either:
- **(A)** objects gain a level/Z association (data‑model change), and the slicer iterates *that level's*
  objects; or
- **(B)** confirm the intended model is "one shared plan stacked per `Level`" (typical‑floor) and filter
  by `PlanOrigin` proximity instead.

This choice changes the slicer's collection step materially and should be settled before coding.

---

## Resolution — what the rewrite did

`SectionGenerator.cs` was rewritten as the object-based pipeline above (level ownership = **infer from
plan position**, with structural objects honouring their stored level). The per-type ad-hoc loops are gone.

- **Section plane.** New `Plane` struct with an `along` axis (section X) **and** a perpendicular `Depth`
  axis. `Front(p)` decides faced vs hidden by depth sign — replacing the old which-side-of-the-line test.
- **`CutSpans(footprint)`** — the single new primitive: the along-spans where the finite cut line passes
  *through* a closed footprint (convex or simple-concave), clipped to `[0,len]`. `LinearCutSpans` applies
  it per-segment for walls/beams/parapets, so a member **parallel** to the cut yields its true overlap.
  Every cut member now gets its **real sliced extent** — no `AlongSpan`, no `SlabBand(0,len)`.
- **Collection once + level assignment.** Objects are read once; structural objects use their stored
  `level`, everything else is assigned to the nearest `PlanOrigin`. `SliceLevel` only touches objects that
  belong to that level → **no duplication**.
- **Per type:** walls/columns/beams/slabs/plinth/parapet `CUT → AR-CONC` over the sliced extent (slabs
  read from **`SLAB` objects**, cantilevers preserved; columns `FFL→soffit`, no floating; walls split
  around cut openings). Doors/windows: `CUT → void`, `BEYOND+faced → elevation`, else **nothing**. Stair:
  `CUT →` `StairPath.Folded` output inserted at the stair's **true along-position** (`min` projected along
  of its own path — no offset/centre/stretch/rebuild); beyond+faced → dashed; else nothing.
- **No fabrication.** The invented roof/floor slab bands are gone; `DrawSite` emits only the ground line +
  earth hatch (site context, not a building member).

**Deliberate interpretation (flag for review):** per the issue-#9 matrix, walls/beams/columns/slabs are
drawn **only when CUT** — beyond walls are *not* drawn as background elevations. This removes the
over-draw you reported; if you want faint background elevations of the far walls, that's a small additive
change. Build is green (net48 / AutoCAD 2024), warning-free. Not yet exercised in a live AutoCAD session.
