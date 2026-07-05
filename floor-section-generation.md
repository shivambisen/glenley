# Floor / building section — how `CCSECTION` generates it

This explains exactly how `CCSECTION` turns **one cut line** into a **combined, full‑height building
section across every floor** — how each storey is sliced, how flat 2D plan objects gain a real
elevation (Z), and how the pieces are stacked and drawn. It is the implementation companion to the
design spec in [`sections-and-elevations.md`](sections-and-elevations.md); the stair *member* section
(`CCSTAIRSEC`) is a different, self‑contained drawing documented in
[`stair-section-math.md`](stair-section-math.md). The plan this slices is built and kept live as
described in [`floor-plan-and-doors.md`](floor-plan-and-doors.md).

The pipeline lives in three files:

- `src/CarsonCore/BuildingModel.cs` — the **Levels** (FFL / height / slab / plan origin) and the
  plan↔building coordinate transforms.
- `src/CarsonCore/SectionGenerator.cs` — the slicer/renderer: per‑level cut, element collection, Z
  projection, stacking, and all the drawn geometry.
- `src/CarsonCore/SectionCommands.cs` — the `CCSECTION` command that picks the cut + placement and
  drives the generator.

---

## 0. The pipeline at a glance

```
 user picks: cut A·B (in one plan)        Building model: ordered Levels
   + a placement point                     each { Index, Name, FFL, Height, SlabThickness, PlanOrigin }
            │                                          │
            ▼                                          ▼
   CCSECTION  → reference level =            SectionGenerator.Build
   nearest PlanOrigin to the cut midpoint            │
            │                                         ▼
            │                       footprint‑relative cut (drop ref PlanOrigin) → dir u, length len
            │                                         │
            ▼                                         ▼
     SectionView {cut, refLevel,        for each Level L:  map the cut into L's plan (+ L.PlanOrigin)
       placement, scale, hash}                          └─► SliceLevel(L): collect crossed objects,
            │                                                 project to real Z (FFL + object heights),
            │                                                 draw at section coords (X=along, Y=Z)
            ▼                                         ▼
   SectionStore.Save (NOD)              DrawShell: roof slab + ground line + earth hatch
```

Everything the generator emits is **tagged** `SectionMarker + view.Id`, so a regenerate erases the
old section and redraws in place. Nothing is hand‑drawn — the section is a derived view (§7).

---

## 1. The Building model — `BuildingModel` / `Level`

Floors are drawn as **separate plans** in the DWG. A `Level` records how one storey sits in the real
building:

```
Level { Index, Name, FFL, Height, SlabThickness, PlanOrigin }
SlabSoffit => FFL + Height − SlabThickness      // underside of the slab above this level
```

- **FFL** — finished‑floor‑level, the real stacked elevation (mm).
- **Height** — floor‑to‑floor height.
- **SlabThickness** — the slab *above* this level (default 150).
- **PlanOrigin** — the base point of this level's plan in the drawing. This is the seam that lets a
  single cut line, drawn in one plan, be mapped into every level's plan.

The list is persisted in the NOD (`CARSON_BUILDING` → `LEVELS`) so the building survives save/reload,
kept sorted by `Index`. Distinct floors point to **different** plans; several levels may share **one**
plan (typical‑floor instancing) — both stack correctly.

**Coordinate transforms** (the whole multi‑floor trick):

```
PlanToFootprint(L, p)  = p − L.PlanOrigin            // strip a plan's origin → shared footprint XY
FootprintToPlan(L, f)  = f + L.PlanOrigin            // place a footprint point into a level's plan
MapCutToLevel(p, ref, tgt) = FootprintToPlan(tgt, PlanToFootprint(ref, p))
```

Because every floor shares the same footprint in X‑Y (floors stack vertically in reality), a cut
expressed in *footprint* coordinates applies to all levels — `MapCutToLevel` re‑plants it into each
level's plan.

---

## 2. One cut line → every floor — `SectionGenerator.Build`

```
1. EraseOld()                                   // remove the previous drawing for this view.Id
2. levels = BuildingModel.Load                  // nothing to draw if empty
3. refLvl = the level whose Index == view.RefLevel  (the plan the cut was drawn in)
4. footprint cut:  fA = cutA − refLvl.PlanOrigin,  fB = cutB − refLvl.PlanOrigin
                   u  = unit(fB − fA),  len = |fB − fA|        (bail if len < 1)
5. for each Level L:  cutA_L = fA + L.PlanOrigin,  cutB_L = fB + L.PlanOrigin
                      SliceLevel(L, cutA_L, cutB_L, u, len)
6. DrawShell(levels, len)                        // roof slab + ground + earth
```

So the cut's **direction and length are constant** across floors; only its position is re‑planted per
level via that level's `PlanOrigin`. The reference level (chosen in `CCSECTION` as the plan whose
origin is nearest the cut's midpoint) defines the footprint frame.

---

## 3. Slicing one storey — `SliceLevel`

For level `L`: `ffl = L.FFL`, `top = FFL + Height`, `soffit = L.SlabSoffit`, and the horizontal
section coordinate of any plan point is its **distance along the cut**:

```
Along(p) = (p − cutA) · u
```

Each model object the cut crosses is collected and projected to its real Z range, then drawn (§5):

| Object | Test | Drawn as | Z range |
|---|---|---|---|
| **Wall** (`WallMaster`) | cut segment crosses the wall centerline | **poché** (hatched) at `Along(ip)`, width = wall width | `ffl → soffit` |
| **Column** (`ColMarker`) | cut passes within `a/2` of the column centre | **poché**, width = `a` | `ffl → soffit` |
| **Beam** (`BeamMarker`) | cut crosses the beam path | **solid‑black** rect (`SolidRect`) | `top−d → top` |
| **Parapet** (`ParapetMarker`) | cut crosses the path | poché | `top → top+d` |
| **Plinth / foundation** (`PlinthMarker`) | cut crosses the path | poché, width `max(w,300)` | `ffl−w → ffl` |
| **Opening** (`OpeningRecord`) | the opening's host‑wall point is within `max(width,200)` of the cut | **elevation rect** at sill→head, on `A-GLAZ` (window) / `A-DOOR` (door) | `ffl+sill → ffl+head` |
| **Stair** (`StairRecord`) | cut crosses the stair path | a developed **stepped flight** (`DrawStair`, §4) | `ffl → ffl + N·R` |
| **Slab band** | always | a horizontal band the full cut width (`SlabBand`) | at `ffl`, thickness `SlabThickness` |

- **Wall / column poché** runs from this floor's FFL up to the **underside of the slab above**
  (`soffit`), the way a cut masonry/concrete element reads in section.
- **Openings**: `Aperture(family)` gives the sill/head — window `(900, 2100)`, door `(0, 2100)` mm
  above FFL — and the opening is drawn as an elevation rectangle (the void/leaf seen behind the cut),
  not poché.
- Per‑level the bottom is always closed with the floor **slab band** at `ffl`.

---

## 4. The stair in a building section — `DrawStair`

The building section draws a stair as a **simple developed stepped profile** spanning the storey
(`ffl → ffl + N·R`), *not* the full architectural switchback of `CCSTAIRSEC`:

```
x = along0;  prev = (x, ffl)
for i = 1..N:
    riser up to (x, ffl + i·R);  line prev→riserTop
    if i < N:
        x += (turning stair AND i == Flight1Risers) ? max(width, going) : going   // a wider gap = the landing
        tread across to (x, ffl + i·R);  line
line (along0, ffl) → (x, ffl + N·R)        // one soffit / flight cross-line
```

So `N` risers / `N−1` treads climb from the floor to the next floor, with one **landing‑width gap**
inserted after `Flight1Risers` on a turning stair, plus a single diagonal soffit line. (Riser `R`,
going `T`, and the per‑flight counts all come from the stored `StairRecord` — Stage‑6 Blondel params;
this routine never re‑solves the stair.)

---

## 5. The shell + the section coordinate system

**`DrawShell`** caps the stack:

- **Roof slab** — a slab band at the top level's `FFL + Height`.
- **Ground line** — a horizontal line at the ground level's FFL, extended a `margin` past each end.
- **Earth** — an `ANSI31` hatch 1500 mm deep below the ground line, outlined, on `S-FNDN`.

**Section coordinates.** All geometry is built in section space and translated to the user's
placement point:

```
SP(along, z) = ( place.X + along ,  place.Y + z )      // X = distance along the cut, Y = real elevation
```

So the horizontal axis is travel along the cut and the vertical axis is true building elevation;
levels stack naturally because each draws at its own `ffl`‑based Z.

**Drawing primitives** (all tag their output `SectionMarker + id`):

| Helper | Geometry | Layer / fill |
|---|---|---|
| `Poche(along,w,z0,z1,layer)` | rect, outline + `ANSI31` hatch | element layer + `A-HATCH` |
| `SolidRect(along,w,z0,z1,layer)` | rect, outline + `SOLID` fill (colour 250) | beams (`S-BEAM`) |
| `SlabBand(x0,x1,ffl,thk)` | horizontal band (outline only) | `S-SLAB` |
| `OpeningRect(along,w,z0,z1,layer)` | rect outline | `A-GLAZ` / `A-DOOR` |
| `Line` / `Outline` / `FillHatch` | line / closed polyline / hatch (sent to bottom) | `A-SECT`, etc. |

Layers are created on demand via `LayerStandards.EnsureLayer` (`INT-WALLS`, `EXT-WALLS`, `COLS`,
`S-BEAM`, `S-PARAPET`, `S-FNDN`, `S-SLAB`, `A-GLAZ`, `A-DOOR`, `A-SECT`, `A-HATCH`).

---

## 6. The command — `CCSECTION`

```
1. Load levels (abort with a hint if none — run CCLEVEL first).
2. Pick cut point A, then B (rubber‑banded from A), then the placement point.
3. refLevel = the level whose PlanOrigin is nearest the cut midpoint   (which plan you drew in).
4. Build a SectionView { Id, CutA, CutB, RefLevel, Placement, Scale }.
5. In one transaction: stamp a content hash, SectionGenerator.Build(view), SectionStore.Save(view).
```

The cut is taken in **whichever plan you drew it in**; step 3 figures out which level that is so the
footprint frame is correct.

---

## 7. Sections are live, derived views

- A **`SectionView`** stores its definition — cut line, reference level, placement, scale, and a
  **content hash** of the model it depends on — persisted in the NOD so it survives save/reload.
- **Regenerate = re‑run §2–§5 from the current model and redraw in place.** `Build` first calls
  `EraseOld()`, which deletes every entity tagged with this view's `Id` (`SectionMarker`), then emits
  fresh geometry tagged the same way. So a section is never edited by hand — change a wall/column/
  beam/opening/stair and regenerating re‑derives the drawing.
- The content hash lets the section detect when the model it depends on has changed (the basis for the
  "stale → auto‑regenerate" behaviour described in the spec).

---

## 8. How this relates to the stair section (`CCSTAIRSEC`)

Two different drawings, deliberately:

- **`CCSECTION`** (this doc) — the whole **building** sliced across floors. Its `DrawStair` shows each
  stair as a plain developed stepped line between two FFLs, just enough to read the stair in the
  building section.
- **`CCSTAIRSEC`** ([`stair-section-math.md`](stair-section-math.md)) — a standalone **stair member**
  section: hatched cut flight, stacked mid connector, folded upper flight, AR‑CONC poché, Toward/
  Against direction, etc. Far more detail than the building section needs.

Both read the same stored `StairRecord` (riser, going, per‑flight counts) and never re‑solve the
stair geometry.

---

## 9. One‑line summary

> A `Level` carries each storey's real `FFL`, height, slab and `PlanOrigin`; the user draws **one**
> cut, which is expressed in the shared footprint frame and re‑planted into every level's plan. For
> each level `SliceLevel` collects the objects the cut crosses, projects them to real Z (walls/columns
> poché `FFL→soffit`, beams solid at the slab, openings at sill→head, the stair as a stepped flight,
> the floor as a slab band), and draws them at section coordinates `(X = along the cut, Y = elevation)`
> translated to the placement point. `DrawShell` adds the roof slab, ground line and earth. The whole
> drawing is tagged to a live `SectionView`, so erasing + re‑deriving keeps it in sync with the model.
