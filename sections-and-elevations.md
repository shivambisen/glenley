
# Cross-cutting — Sections & Elevations (multi-floor, live, professional)

Generate professional building **sections** and **elevations** from the model: define **one cut**
and get a **combined full-height section across all floors**, drawn to the standard of the reference
set, and kept **live** — add/move a wall, column, beam, opening, or stair on the cut line and the
section updates. This spec is shared by all the Stage-5 sub-stages (5A–5F). Read it first.

> Doctrine: a section/elevation is a **derived view**, never hand-drawn. It re-derives from the
> model and stays in sync. The user never edits section geometry directly.

---

## 1. The multi-floor decision (the architecture — this is the "you decide" part)

Floor plans are drawn **separately** (side-by-side or in separate spaces). We do NOT ask the user to
draw a section per floor. Instead:

- A **Building model** holds an ordered list of **Levels**, each with:
  `{ index, name, FFL (real elevation), floor-to-floor height, slab thickness, planOrigin }`.
  `planOrigin` is the base point of that floor's plan in the DWG, so we can transform between
  *plan coordinates* and *building (real-world stacked) coordinates*.
- The user draws the **cut line ONCE** (in one reference plan). Because every floor shares the same
  building footprint in X-Y (floors stack vertically in reality), the cut's X-Y applies to all
  levels; we map it into each level's plan via that level's `planOrigin`.
- **The generator does the floor-wise slicing automatically.** For each level it collects the
  objects the mapped cut crosses, projects them to that level's real Z (from FFL + object heights),
  then **stacks all levels vertically by FFL** into one combined section.
- **Distinct vs typical floors:** levels may point to different plans (distinct floors) or several
  levels may reference the *same* plan (typical-floor instancing). Both produce a correct stack.

This mirrors the proven approach in the old repo (BuildingModel persist/recover +
`draw_building_section`: one cut propagated to all floors → stacked full-height view).

## 2. The height model (how 2D plan objects gain Z for the section)

Per level, from the Building model + Config defaults:

| Object | Section representation | Heights from |
|--------|------------------------|--------------|
| Wall (cut) | poché rectangle, FFL → underside of slab above | level FFL + floor-to-floor − slab |
| Column (cut) | poché rectangle, continuous through levels | spans level(s) |
| Beam (cut) | solid-black rectangle at slab; gives "beam bottom" level | level FFL + height − beam depth |
| Slab | horizontal band at each FFL | level FFL, slab thickness |
| Door/Window | void in cut wall, or elevation outline behind, at sill→head | aperture XData sill/head (Config) |
| Stair | stepped flights + flight cross-lines + landing, between two FFLs | Stage-6 stair Blondel params |
| Plinth / foundation | below ground FFL + earth hatch | Config plinth/road levels |
| Parapet / terrace | above top slab | top level + parapet height |

## 3. Anatomy of the drawn section (match the reference images)

- **Grid bubbles + datums** dropped from the plan grid, labelled (A–G / 1–7).
- **Level datum lines + FFL markers** down the right side with real elevation values (ROAD ±0'-0",
  PLINTH, SETBACK, GROUND/FIRST/SECOND FLOOR FFL, LINTEL LVL, BEAM BOTTOM, TERRACE, PARAPET).
- **Beams** solid-black at each slab; **slabs** as bands; **columns/walls poché** where cut.
- **Staircase** stepped, with flight-above/below cross lines + landings.
- **Doors/windows** as elevation behind the cut at correct sill/lintel heights.
- **Vertical dimension chains** on the left (floor-to-floor, sill, lintel).
- **Plinth + foundation + earth hatch + road level**; **parapet/terrace** on top.
- **Room labels** in cut spaces. Everything on standard section layers via LayerStandards.

## 4. Sections are LIVE derived objects

- A **SectionView** object stores its definition: cut line (in building coords), the level set,
  placement point, scale, and a **content hash** of the model objects it depends on. Stored in the
  NOD/XData so it survives save/reload.
- **Regenerate** = re-run §1–§3 from the current model and redraw in place.
- **Live update:** a reactor watches CC objects; when one that crosses (or could cross) the cut line
  is added/moved/edited, the dependent SectionView is marked **stale** and regenerates (auto, debounced)
  — so dropping a beam/column on the cut line makes it appear in the section. `CCSECTIONUPDATE` forces
  a rebuild; a "stale" badge is the fallback if auto-regen is deferred.
- Guard recursion (regen must not retrigger the reactor) and only react to OUR objects.

## 5. Elevations

`CCELEVATION` is the same machinery without the cut: pick a view direction, orthographically project
the outward face across all levels — wall/parapet outlines, floor lines, door/window **elevations**
at correct heights, no poché. Same Building model, same live-update SectionView mechanism.

## 6. Prerequisites (must exist before the section generator, 5C)

1. **Levels / Building model** (5A) — multi-floor foundation.
2. **Beams + slabs (+ plinth/parapet)** as objects with Z data (5B).
3. **Staircase object** (Stage 6) — the section projects it for stair-in-section. **Build Stage 6
   before 5C**, or the section's stair step has nothing to derive from.
