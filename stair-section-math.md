# Stair Section — how it's generated (the math behind it)

This explains exactly how `CCSTAIRSEC` builds a stair **section** from a stair drawn with
`CCSTAIR`, and in particular **how it knows the number of steps in each flight** and the
mid‑flight connecting run, with no manual input.

The whole pipeline lives in these files:

- `src/CarsonCore/StairSolver.cs` — pure step math (riser / going / count).
- `src/CarsonCore/StairPath.cs` — geometry: tread placement, flight/landing detection, the
  developed section (`Runs` → `Folded`).
- `src/CarsonCore/StairData.cs` — the stored `StairRecord` (path + profile) and
  `ComputeElevations` (per‑run start heights).
- `src/CarsonCore/StairCommands.cs` — the `CCSTAIR` / `CCSTAIRSEC` / `CCSTAIRSPLIT` commands that drive it.

The same `StairPath.Runs → StairPath.Folded` engine is reused **verbatim** by the whole‑building
section (`CCSECTION`, `SectionGenerator.cs`) whenever its cut plane crosses a stair — so a stair in a
building section and the same stair drawn with `CCSTAIRSEC` share identical geometry and line
conventions by construction (see §8).

---

## 0. The pipeline at a glance

```
H (floor-to-floor)            clicked CORNER path
        │                              │
        ▼                              ▼
  StairSolver.Solve            StairPath.Centerline      (corner path offset inward by width/2)
   → N, riser, going                   │
        │                              ▼
        │                    ClassifySegments  ── direction-based: flight | landing | connector
        │                              │
        │                              ▼
        │                    FlightTreadCounts ── walks the path placing treads (= the PLAN's steps)
        │                              │
        └──────────────┬──────────────┘
                       ▼
                   StairPath.Runs   → ordered runs: Flight(k) / Landing / Split-landing(Steps)
                       │
                       ▼
            StairRecord.ComputeElevations  → each run's start height Z   (stored profile)
                       │
                       ▼
              StairPath.Folded  → SWITCHBACK section (cut = Bottom/Upper/Full; faces Toward/Against the
                                  upper flight): the cut flight + its landing/floor = AR-CONC hatch (normal
                                  wt); the beyond side (stacked connector + upper flight) = bold, solid
                                  (Toward) / dashed (Against).
```

Everything downstream is derived; nothing is hand-entered. The connector (mid‑flight) step
count is **computed from the geometry**, not typed in.

---

## 1. Step dimensions — `StairSolver.Solve` (Blondel)

Given the floor‑to‑floor height **H**:

1. **Number of risers** `N` — start from the ideal riser (175 mm) and nudge until the actual
   riser lands in the comfortable band:

   ```
   N = round(H / 175)
   while H/N > 190 : N++      // riser too tall
   while H/N < 150 : N--      // riser too short
   ```

2. **Actual riser** `R = H / N`.

3. **Going (tread depth)** `T` from the Blondel comfort rule `2R + T ≈ 620`, clamped to the
   usable tread band:

   ```
   T = clamp(620 − 2R, 250, 300)
   ```

4. **Total treads** `= N − 1` (a flight of `N` risers has `N − 1` treads — the top riser lands
   on the floor/landing, it has no tread).

> **Worked example (your stair).** `H = 3000` → `N = round(3000/175) = 17`, `R = 3000/17 ≈ 176`,
> `T = 620 − 2·176 = 267`. Total treads `= 16`. This is exactly the `Tread = 267  Riser = 176`
> the command prints.

---

## 2. The centerline

You click the **corners** of one footprint edge. The centerline is that corner path **offset
inward by half the width** (`StairPath.Centerline` → `WallBuilder.VertexOffsets`). All step and
flight math runs along this single polyline. Its interior vertices are the **turning points**.

---

## 3. How many steps are in each flight — the core question

The steps per flight are **counted the same way the plan draws them**, by walking the centerline
and dropping a tread every `going` — `StairPath.FlightTreadCounts` (the same loop as
`TreadPositions`, which draws the plan):

```
d = going, 2·going, 3·going, …          // candidate tread positions along the centerline
place a tread at d  UNLESS:
   • d is within width/2 of an interior vertex   → it's a LANDING zone (no treads bleed in), or
   • the segment d falls on is PERPENDICULAR to the main flight axis → it's the connector, skip
stop when N−1 treads are placed, or the path ends
```

- A **flight** is then a maximal run of consecutively‑placed treads.
- **Steps in that flight = the number of treads placed in it.** That's the count you see in plan,
  so the section matches the plan by construction.

Two rules make this robust:

- **Landing zones** (`± width/2` around each interior vertex) keep treads from bleeding into a
  turn, so the count of a flight stops where the landing begins.
- **Perpendicular skip** (see §4) means a connecting run that crosses the stairwell never gets
  counted as flight steps.

> **Worked example.** Your path is `flight (2951 mm) · connector (1513 mm) · flight (2148 mm)`.
> Walking at 267 mm and skipping the landing zones, the walk places **9** treads in the first
> flight and **6** in the last → `treadCounts = [9, 6]` (this is the `[diag]` line the command
> prints).

---

## 4. Flight vs landing vs connector — by **direction**, not just length

`ClassifySegments` decides what each centerline segment is. The trick is that it uses the
segment's **direction relative to the main flight axis**, not only its length:

```
mainAxis   = direction of the LONGEST segment           // the flights run along this
along[i]   = |dir(segment i) · mainAxis| > 0.70          // ~parallel to the flight axis?
isFlight[i]= length[i] > 1.5·width  AND  along[i]         // long AND along the axis
```

So:

| Segment | Condition | Classified as |
|---|---|---|
| Long, runs along the flight axis | `len > 1.5·width` & parallel | **Flight** |
| Short, along the axis | `len ≤ 1.5·width` & parallel | **Landing** |
| Runs **across** the axis (any length) | not parallel | **Connector** (a landing that carries the level change) |

This is why a long connecting run is **not** mistaken for a third flight: it is perpendicular to
the section cut, so it is treated as the turn's level change, never drawn as side‑profile steps.

`CollapseLandingGroups` then merges a run of consecutive landings/short‑connectors (`≤ 3` risers)
into a **single turn**, remembering the first and last landing's true plan lengths
(`Length`, `Length2`). Bare turns (two flights meeting with no drawn landing) get a reserved
landing of one stair‑width.

---

## 5. The mid‑flight connector step count (auto, no `CCSTAIRSPLIT`)

`StairPath.Runs` assembles the ordered runs and then **accounts for every riser of the design
height**:

```
flightRisers = Σ (steps of each flight)          // from §3, e.g. 9 + 6 = 15
extra        = N − flightRisers                  // e.g. 17 − 15 = 2
```

The `extra` risers are exactly the ones that the flights don't climb — i.e. the **connecting
run between the two landings**. They are assigned as the turn's **Steps**:

```
if extra > 0:
    pick the interior turn (prefer one with two distinct landings) and set its Steps = extra
else:
    a straight run / flat landing — fold the leftover into a flight
```

So the connector step count is **derived**: `connector = N − Σ flight steps`. For your stair that
is `17 − (9 + 6) = 2` → the profile prints `Landing(…; split 2 steps)`. No number is typed in;
`CCSTAIRSPLIT` exists only as a manual override for unusual paths.

The result is the **developed profile**, e.g.:

```
Flight 9 → Landing(split 2) → Flight 6        (9 + 2 + 6 = 17 = N) ✓
```

---

## 6. Heights — `ComputeElevations`

Walk the runs once, stamping each run's **start elevation** `Z`:

```
z = 0
for run in profile:
    run.Z = z
    z += run.Rise · R          // Rise = flight steps, or a split landing's Steps, or 0 for flat
```

Because the connector's Steps are part of this single pass, the two landings end up exactly
`Steps · R` apart, and the whole stair totals `N · R = H`.

---

## 7. Drawing the section — `StairPath.Folded`

### 7a. A SWITCHBACK section — cut side vs beyond side

`Folded` draws a **switchback**: each flight is drawn in its plan direction (`Dir`); a flight that
**reverses** folds back from the turn corner and stacks over the one below. The drawing splits into two
sides:

- **Cut side** — what the plane slices: the **cut flight**, the **landing on its side**, the **floor slab
  on its side**. Drawn SOLID, normal weight, filled with **AR‑CONC**.
- **Beyond side** — everything past the plane: the mid **connector** (the stacked steps), the **upper
  flight**, the far landing/floor. Drawn **BOLD** and **not hatched** — SOLID (Toward) or DASHED (Against).

**Which flight does the plane cut?** `CCSTAIRSEC` asks `Flight cut by the section [Bottom/Upper/Full]
<Bottom>`, which sets `Folded`'s `cutFlight` argument:

| Choice | `cutFlight` | Cut side (hatched) | Beyond side (bold) |
|---|---|---|---|
| **Bottom** (default) | `1` | first flight + its landing/floor | upper flight + its landing/floor |
| **Upper** | `-1` | last flight + its landing/floor | bottom flight + its landing/floor |
| **Full** | `0` | **every** flight, landing and floor | (nothing beyond) |

The cut‑side landing and floor slabs **follow the cut flight** (`landCut`/`botCut`/`topCut` in `Folded`):
picking *Bottom* hatches only the bottom‑side landing and floor, never the upper one. **Full** is the
fully‑developed section — all concrete cut and hatched, nothing drawn beyond the plane.

```
                                     ┌────────┐  ← upper flight (beyond → BOLD)
                          ┌────────┐ │  stacked
   bottom flight (cut) ──►│ /\/\/\ │ │  connector (beyond → BOLD)
   hatched, normal wt     └────────┘ │  ┌────┐
                            ▲        └──┤    │ ← Landing 1 (cut side → hatched)
   bottom floor (cut → hatched)        └────┘
```

A SPLIT TURN expands to **Landing 1 (cut‑side slab)** + the **stacked connector** (the mid flight); the
upper flight then folds back over the lower one. Every cut slab shares one depth `slabT`, and a flight's
**vertical end faces** sit on the abutting floor/landing edges, so neighbours meet with zero gap.

### 7b. Section direction — Toward / Against the upper flight

`CCSTAIRSEC` asks which way the section **faces the upper flight** (default **Toward**). It changes only
how the *beyond side* (mid connector + upper flight + far landing/floor) is drawn — never the geometry:

- **Toward** — looking at the upper flight, so it is **visible** → drawn **SOLID + bold** (the connector
  also shows its stacked step nosings).
- **Against** — facing away, so it is **hidden** → drawn **DASHED + bold** (HIDDEN linetype, no nosings).

Either way the beyond side is **bold** (~0.30 mm) so it stays distinct from construction lines.

### 7c. The rendering matrix

| Element | Toward view | Against view |
|---|---|---|
| **Cut flight** | Section + AR‑CONC hatch (normal wt) | Section + AR‑CONC hatch (normal wt) |
| **Cut‑side landing + floor** | Section + AR‑CONC hatch | Section + AR‑CONC hatch |
| **Connector** (mid flight, stacked) | Solid + bold + step nosings | Dashed + bold, no nosings |
| **Upper flight + far landing/floor** | Solid + bold | Dashed + bold |

(The table is for **Bottom**; **Upper** just swaps which flight is the cut row and which is beyond.)
Under **Full** (`cutFlight = 0`) every flight, landing and floor is on the cut side — all AR‑CONC
hatched at normal weight — so nothing is drawn beyond the plane and the Toward/Against choice has no
visible effect.

Every slab is emitted as **one closed boundary polygon** (`FoldedResult.Boundaries`), tagged `Hatch`
(cut → AR‑CONC) and `Solid` (solid vs dashed). The renderer draws each as a **single closed `Polyline`** —
the watertight outline. Cut slabs are normal weight with an **associative `AR-CONC` hatch** (PatternScale
`0.5`) off that same polyline (no gaps/leaks); beyond slabs go on a dedicated **bold ~0.30 mm** layer,
solid by default and switched to the **HIDDEN** linetype for the Against (dashed) view. Before hatching,
the renderer prints each boundary's vertex / `Closed` / `Area` / duplicate‑vertex check and **aborts the
fill** (keeping the outline) on a degenerate loop.

### 7d. The connector (middle flight) — the stacked steps

The connector carries the level change between **Landing A** (at `y`, the landing the flight arrives at)
and **Landing B** (at `y + m·R`, the landing the upper flight leaves from). It is **never cut**, so it is
drawn as the **stacked steps** (a front‑elevation block): `m = N − Σ(flight steps)` (§5); rise `m·R`; the
connector block spans `max(lenA, lenB)`; depth `slabT = max(1.5·R, 150)`.

**Each landing keeps its OWN measured plan length.** Landing A's horizontal length is `Length` and Landing
B's is `Length2`, taken straight from the collapsed turn (§4) — they are **never** normalised to the stair
width or a default, so the section overlays the plan horizontally (every landing edge aligns with the
plan). Only the landings' *horizontal* lengths come from the plan; all vertical geometry (rise, slope,
waist, `slabT` thickness) is independent of them.

**How `Folded` draws it.** Landing A `(bl, y)…` and Landing B `(bbl, y+m·R)…` are separate closed slabs at
their own lengths; the connector is one closed boundary `(cbl, y) (cbr, y) (cbr, y+m·R) (cbl, y+m·R)` —
SOLID (Toward) with a horizontal step nosing at each `y + i·R`, or DASHED (Against, HIDDEN linetype, no
nosings). Each landing is **hatched only when its flight is the cut one** (so picking *Bottom* leaves the
upper landing un‑hatched).

```
   each landing at its own plan length (e.g. A = 850, B = 1450), connector m = 2 between them:
   ┌────────────────────────────┐   Landing B  (len = Length2 = 1450)
   │────────────────────────────│   ← connector step nosings (rise m·R), block = max(lenA,lenB)
   └───────────────┘                Landing A  (len = Length = 850)
```

---

## 8. The same engine draws stairs in the building section

`CCSTAIRSEC` is the **member** section — one stair, drawn on its own. The whole‑building section
(`CCSECTION`, documented in [`floor-section-generation.md`](floor-section-generation.md)) does **not**
re‑implement any of the math above: when its cut plane crosses a stair, `SectionGenerator.DrawStair`
calls the exact same two functions —

```
StairPath.Runs(centerline, risers, going, width)                      // developed profile (§3–§5)
StairPath.Folded(origin, riser, going, width, runs, cutFlight, dir)   // switchback geometry (§7)
```

— then `DrawFolded` paints the returned `Boundaries` into the building section at the stair's
`(along, FFL)`:

- **Cut slabs** (`Hatch = true`) merge into the building section's structure with its concrete fill.
- **Beyond slabs** go on the **shared bold layer** (`StairCommands.EnsureBoldLayer`, made `public` for
  exactly this reuse): SOLID when the storey's view faces the flight, **HIDDEN** (dashed) when it faces
  away — the same convention `CCSTAIRSEC` uses for Toward/Against.

The `cutFlight` and `dir` are **derived from the building cut**: which flight the cut line crosses and
which way the section looks. So a stair in a building section and the same stair drawn standalone with
`CCSTAIRSEC` are pixel‑for‑pixel the same drawing — there is one stair‑section engine, not two.

---

## 9. Why earlier versions miscounted (history / gotchas)

- **Counting steps from segment length** (`round(len/going)+1`) over‑counted, because it ignored
  the landing zones the plan actually skips. Fixed by counting with the *same* tread walk as the
  plan (§3).
- **Classifying by length only** turned a long perpendicular connector into a third *flight*.
  Fixed by the **direction** test (§4).
- **Rebalancing flights to equal counts** when a split was applied threw the per‑flight numbers
  off (e.g. 9/6 → 8/7). Removed — flights keep their plan counts; only the leftover moves.
- **Drawing the mid connector as an *inclined* developed run** — the user wanted the **stacked** block
  kept (landing 2 directly above landing 1) and the upper flight folded back. Reverted to the stacked
  connector + switchback fold (§7d); the connector is never hatched.
- **Hatching both landings, and leaving the beyond side thin** — when *Bottom* is cut, only the **bottom‑
  side** landing/floor should be hatched (not the upper landing), and the beyond side (mid connector +
  upper flight) must read **bold**. Fixed: hatch follows the cut side; beyond geometry is bold, SOLID
  (Toward) or DASHED (Against) (§7b–§7c).
- **Rendering from loose line segments + a separate fill** — outlines came apart at the seams
  (waist↔landing, landing↔flight) and the hatch leaked or under‑filled. Fixed by emitting each slab as
  **one closed polyline** that is both the outline and the **associative AR‑CONC** hatch boundary, with a
  vertex‑count / `Closed` / `Area` / duplicate‑vertex debug print and an abort‑the‑fill gate for bad loops (§7c).
- **Flight end faces cut PERPENDICULAR to the pitch** — the soffit ended off to the side and dipped
  below the floor, so the waist never met the bottom landing (a visible gap) and the hatch under‑filled
  the lower waist. Fixed by capping each flight with **vertical end faces** of depth `slabT` (the same
  depth used by floors, landings and turns), so the flight's bottom face coincides with the floor/landing
  edge and its top face with the turn/landing edge — adjacent slabs share those edges exactly, with zero
  gap, and the closed loop fully encloses the waist.

---

## 10. One‑line summary

> **Steps per flight = the treads the plan drops along the centerline (one every `going`, skipping
> landing zones and perpendicular runs). The connector = `N − Σ flight steps`. Heights accumulate
> `Rise · R` per run. For drawing, `Folded` produces a SWITCHBACK: the cut flight + the landing/floor on
> its side are one closed polyline each with an associative AR‑CONC hatch (PatternScale 0.5, no
> gaps/leaks), normal weight. Everything beyond the plane — the stacked mid connector, the upper flight,
> the far landing/floor — is BOLD (~0.30 mm) and un‑hatched: SOLID when the section faces Toward the upper
> flight (visible) and DASHED (HIDDEN linetype) when Against. Picking Bottom hatches only the bottom‑side
> landing, never the upper one.**
