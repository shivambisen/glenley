# Cross-cutting — Rooms, Room-Type Taxonomy & Furnishing Engine

The "tell it the room type → it fills the room with furniture that fits, avoids the staircase, and
snaps the TV to the wall" feature. **Deterministic and template/rule-based — NOT AI.** YQArch does
this with `IJ` (auto-arrange furniture), `WC` (arrange WC/shower), `JJ` (make room), `MJ` (area);
we add full containment, anti-collision, and a hover ghost preview.

This spec is shared by **Stage 9 (Rooms)**, **Stage 10 (taxonomy + templates)**, and **Stage 11
(arrangement engine)**. Read it before any of them.

> Doctrine boundary: plan-level design stays forbidden — **you** draw the walls and define the
> room. Furnishing a room you've already defined is allowed because it's bounded and rule-based.

---

## 1. The Room object (Stage 9)

- A **Room** = a closed loop of walls → boundary polygon, with: name, room **type** (see taxonomy),
  area, and the doors/openings on its boundary. Stored as XData like every other CC object.
- `CCROOM` detects the closed wall loop around a picked point (YQArch `JJ`) and creates the Room;
  `CCAREA` tags area (YQArch `MJ`). The room type can be set at creation or at furnish time.

## 2. Room-type taxonomy (Stage 10)

Room types are grouped by **building type**, plus a set of **common spaces** shared by all building
types. The user picks a building type → gets its relevant room types. Extensible — add entries, not
code.

| Building type | Representative room types |
|---|---|
| Residential | living, dining, master bed, bedroom, kitchen, toilet/bath, balcony, study, store |
| Hotel | guest room, **sitting/lounge area**, lobby/reception, restaurant, bar, **conference hall**, spa, back-of-house |
| Hospital / healthcare | ward, **ICU**, OT, consultation, **waiting area**, nurse station, pharmacy, toilet |
| Office / commercial | open workstations, private cabin, **conference hall**, meeting room, reception/waiting, pantry, server room, toilet |
| Gym / fitness | workout floor, cardio, free-weights, locker room, reception, shower/toilet |
| Retail / mall | shop unit, food court, atrium, toilet, **parking** |
| Education | classroom, lab, library, auditorium, staff room |
| Parking / infra | **parking lot**, bike parking, ramp, EV bay |

**Common spaces (all building types):** toilet/restroom, kitchen/pantry, **conference hall**,
meeting room, **waiting/reception area**, lobby, corridor/circulation, lift/stair core, store,
electrical/server room, **ICU** (healthcare), **parking lot**, **rooftop solar-panel grid**, water
tank, MEP shaft.

## 3. Furnishing strategies (Stage 11)

Each room type maps to a **template** that uses one or both strategies:

- **Template arrangement** — an ordered list of components with placement rules (living, bed,
  toilet, kitchen, conference, ICU, waiting…).
- **Grid / array layout** — tile a unit across the room with clearances (parking stalls, solar
  panels, gym equipment, office desks, auditorium seating).

### Placement-rule vocabulary
- `AgainstWall(side)` — wardrobe, sofa, counter.
- `Corner` — corner shower, corner sofa.
- `Centered` — conference/dining table, bed centered on a wall.
- `WallMounted(face, height)` — **TV**, mirror, wall cabinets (thin element drawn on the wall face).
- `CounterRun(walls) + TileHatch` — kitchen / bathroom counters along walls + floor/wall tile hatch.
- `Clearance(d)` — required circulation gap around/between items.
- `FaceInto(center)` — orientation toward the room.
- `KeepClear(obstacles)` — never overlap door-swing arcs, stairs, columns, other furniture.

### Example templates
- **Toilet/bath:** WC + washbasin/vanity (counter-on-wall) + shower/bath in corner + mirror
  (wall-mounted) + floor & wall **tile hatch**. (YQArch `WC`.)
- **Kitchen:** base cabinets + **counter run along walls** (L/U/galley) + sink + hob + fridge +
  overhead cabinets + floor tile hatch. (YQArch kitchen arrange.)
- **Bedroom:** bed centered on a wall + bedside tables + wardrobe against wall + **TV wall-mounted**.
- **Living:** sofa set + coffee table centered + **TV unit wall-mounted** + console.
- **Conference hall:** conference table + chairs centered + screen on end wall.
- **Parking lot:** grid of stalls (e.g. 2.5×5 m; accessible 3.6×5 m) + aisles + direction arrows.
- **Solar grid:** array of panels with row spacing + tilt note.

## 4. Hard constraints (the "smart" part — all deterministic, Stage 11)

1. **Containment** — every component footprint stays fully **inside the room boundary** (minus a
   wall offset). Nothing pokes out.
2. **Anti-collision** — components never overlap each other, walls, **columns, stairs**, or
   **door-swing clearances**. If a staircase occupies part of the room, the engine arranges around
   it (treat all existing CC objects as obstacles).
3. **Clearances** — keep template-defined circulation gaps (e.g. ≥ door width in front of doors,
   gangways between furniture).
4. **Wall snapping** — `AgainstWall` / `WallMounted` / `CounterRun` items snap to the actual wall
   faces and orient correctly.
5. **Deterministic + reproducible** — same room + type + obstacles → same arrangement. If it can't
   fit everything, it places what fits in priority order and **reports what it skipped** (never
   silently overlaps or overflows).

## 5. Components come from LEARNED PRESETS first

Furniture/fixtures are `IObjectType` entries in the **Type Catalog** (see `type-catalog-and-swap.md`).
The furnishing engine sources each template component **from the learned presets first** — the
imported library blocks (toilet, kitchen, bed, sofa, car…) the user has ingested — and falls back to
a **procedural** symbol only when no learned preset matches.

- **Preset-preference routing:** a template asks for a generic role (e.g. `wc`, `kitchen-counter`,
  `bed-double`, `sofa`); a preference map resolves that role to the **best matching learned preset
  block**, else to the procedural component. (Mirror the old repo's CategoryAliases / TryBuildPreferred.)
- Every catalog entry — learned preset or procedural — exposes a **measured footprint** so the
  solver can place + collision-check it identically regardless of source.
- `CCSWAP` can therefore switch a placed item between learned-preset variants and the procedural one.

## 6. Interaction — `CCFURNISH` with hover ghost (Stage 11)

1. `CCFURNISH` → pick a Room (or auto-detect) → choose/confirm room type.
2. Engine solves the arrangement against the room's real obstacles.
3. **Hover GHOST preview** — show the proposed layout as faded **transient graphics** that track
   the cursor / update live (AutoCAD `Jig` / `TransientManager`). Cycle a key for alternate valid
   arrangements (deterministic variants). 
4. **Accept** → commit real geometry on furniture layers; **Esc** → cancel, nothing drawn.
