# Section + plan issues — root-cause report (round 2)

> Analysis only. The 9 reported issues fall into **two different subsystems**. Fixing them in the
> section renderer alone cannot resolve #1–#3.

## ⚠️ First: which build is running?

When I last rebuilt, **AutoCAD held `load\CarsonCore.dll` locked**, so the fresh DLL went to
`src\CarsonCore\bin\Debug\` but the load copy was **not** updated. A loaded .NET assembly can't be
hot-swapped — the new renderer only takes effect after an **AutoCAD restart + NETLOAD**. Several of the
screenshot symptoms (beyond-wall outlines, full-width slab band, openings drawn everywhere) match the
**old** renderer. So before refactoring we must confirm the screenshot reflects the new code, or part of
this report describes already-replaced code. (See questions at the end.)

## The section renderer does NOT mutate the model

`SectionGenerator` opens `ForWrite` only: the modelspace **container** (`:63`, to append), the
**draw-order table** (`:482,:654`), a Region **it created** on hatch failure (`:413`), and its **own**
`SECTION`-tagged output in `EraseOld` (`:689`, matched by the section's id). It reads walls/beams/columns/
openings/stairs `ForRead` and emits only new tagged entities. **It cannot be the cause of #1–#3.**

---

## Group A — plan mutation (#1, #2, #3): the wall-heal / reactor subsystem

The cause is `WallHealer` + `WallReactor`, **not** the section.

- **`WallReactor`** (`WallReactor.cs:161,175`) listens to `ObjectModified`/`ObjectErased` on the whole
  database and, on the next idle, runs `WallHealer.Heal()` for **any** Carson wall/column/opening edit.
- **`WallHealer.HealAll`** (`WallHealer.cs:59`) is **global and destructive**: it enumerates **every**
  AXIS/COL/FACE/SYM in the entire modelspace (no plan/level scoping — `:77`), **erases all** face lines
  and **all** opening-symbol blocks (`:119-122`), then rebuilds them from scratch.

| # | Why it happens |
|---|---|
| **1. Undo in one plan affects another** | Heal regenerates **all** walls everywhere, so editing plan A rewrites plan B's face lines too; the undo stack then spans both. If two levels share a `PlanOrigin` (typical-floor), they're literally one set of geometry. Root: heal is **modelspace-wide**, not per-plan. |
| **2. Deleting one window deletes all openings** | A symbol erase → `pendingDeletes` + `Heal` (`WallReactor.cs:185`). `HealAll` erases **every** symbol (`:121-122`) then redraws one per `OpeningRecord` (`:194`). If any redraw throws (swallowed at `:255`) or the txn aborts, the survivors are erased but not redrawn → all gone. Root: **all-or-nothing global regenerate**. |
| **3. Removing a window leaves a hole** | Plan walls are **destructively cut** by `BreakRegion` subtraction per opening (`:174-181`); the gap is baked into regenerated FACE lines. It only re-closes on a full re-heal — which **stands down during undo/redo** (`WallReactor.cs:163,177`). Your intent ("openings should live only in section geometry; original wall unchanged") is an architecture change: stop destructively breaking the plan wall. |

---

## Group B — the section renderer (#4–#9): `SectionGenerator.cs`

| # | Responsible code | Why |
|---|---|---|
| **4. Stair drawn multiple times** | `SliceLevel` stair loop + `DrawStair`/`DrawFolded` | The stair is assigned to a level by nearest `PlanOrigin` and drawn **once per level sharing that origin** — a stair spanning floors repeats at each FFL. And `DrawStair` **reconstructs** it via `StairPath.Runs/Folded` in the generic generator instead of inserting one CCSTAIRSEC result. (Within one cut stair, hatched cut-flight + bold beyond-flight is the correct switchback, which can read as "extra outline".) |
| **5. Wall hatch wrong** | `HatchConcrete` (`:~390`) | **All** cut concrete — walls, beams, slabs, columns, stair — is merged into **one** region with **one `AR-CONC`** hatch. No material distinction, so walls get concrete hatch. Walls need a **masonry** pattern; only concrete members need `AR-CONC`. |
| **6. Beam hatch incomplete** | `HatchConcrete` fallback + scale | When the global union fails, the fallback `FillHatch` hatches each loop at `AR-CONC` scale 0.5, under-filling a thin beam; a thin beam merged into a multi-Z region can also be dropped. Beams need their **own closed-boundary** hatch at an appropriate scale. |
| **7. Opening elevations mis-placed / unconditional** | `DrawBeyondOpening` + opening loop | **Old** renderer drew every non-cut opening (visible *or* hidden dashed), no front-only cull, no along-range gate. **New** renderer already projects `along(center)` and gates on `Front()` + in-view — so this is largely fixed *if the new DLL is loaded* (still doubled per shared-origin level). |
| **8. Columns float** | column poché in `SliceLevel` | Column Z = `FFL → soffit` where `soffit = FFL+height−SlabThickness` (**nominal**), not the true underside of the **actual** beam/slab above the column. So it stops at a nominal plane, not a real face. Needs true intersection with the member above. |
| **9. Not object-based** | `SliceLevel` structure | Per-type decisions are inlined and the stair is reconstructed generically. Missing an explicit per-object **CUT / VISIBLE-BEYOND / HIDDEN / NOT-VISIBLE** classification + per-object render dispatch, with the stair handled as **insert-once CCSTAIRSEC output**. |

---

## Refactor plan (after the two questions below)

**Section renderer (#4–#9):**
- Classify each object once → `CUT / VISIBLE_BEYOND / HIDDEN / NOT_VISIBLE` → dispatch to a per-type
  renderer. No stair handling in the generic loop.
- **Stair:** build the section via the CCSTAIRSEC engine **once** for the storey it's cut in, emit as one
  self-contained tagged group at the stair's true X; skip it everywhere else.
- **Hatch by material:** walls → masonry pattern; beams/slabs/footings/stair-waist → `AR-CONC`. Each from
  its own closed boundary (no cross-material merge), so every region fills completely.
- **Columns:** clip the top to the true underside of the beam/slab that sits above them.

**Plan mutation (#1–#3) — only if in scope:** scope `WallHealer` to the edited plan (stop modelspace-wide
regenerate), make symbol regenerate incremental (don't erase survivors), and/or stop destructively
breaking plan walls so an opening removal can't leave a hole.

---

## Resolution — what was implemented (build green, both subsystems)

### Section renderer — `SectionGenerator.cs` (#4–#9)
- **#4 stair once:** stair handling moved out of the per-level loop into `DrawStairs`, which renders each
  stair **exactly once** at the lowest level sharing its plan origin, via the CCSTAIRSEC engine. The
  generic passes never touch a stair.
- **#5 / #6 hatch by material:** the single AR-CONC merge is gone. Each cut member is now outlined and
  hatched to its **own exact closed boundary** by material — walls/parapet → masonry (`ANSI31`),
  columns/beams/slabs/footings/stair-waist → `AR-CONC` (associative to the boundary, with a polygon-loop
  fallback). Thin beams fill fully.
- **#7 openings:** explicit `ClassifyPoint` → only `VISIBLE-BEYOND` (faced side + within the section
  width) is drawn as an elevation, positioned by projection onto the plane; cut openings are voids;
  hidden / off-view draw nothing.
- **#8 columns:** `ColumnTopZ` clips each column to the **true underside of the beam above it** (or the
  floor slab) — no nominal-soffit gap.
- **#9 object-based:** per-object `Rel` classification (`Cut / VisibleBeyond / Hidden / NotVisible`) then
  dispatch; the stair is insert-once engine output, never generic reconstruction.

### Plan mutation — `WallHealer.cs` + `WallReactor.cs` (#1–#3)
- **Identity de-dup (root cause of #2, your own hypothesis):** `DeduplicateIdentities` runs first on every
  heal. Copied plan geometry that shares Carson XData GUIDs gets fresh identities — walls/columns reassigned
  in place (pass 1, before symbols), copied opening symbols given their **own** `OpeningRecord` (retargeted
  to the wall under them) (pass 2). So each wall/opening is independent; deleting/editing one no longer
  touches its copy. **No-op when there are no duplicates.**
- **#1 per-plan scope:** the reactor records which plan region each edit touched (`NotePoint`); `HealAll`
  builds a `scope` predicate from those points and regenerates only that plan's walls/faces/symbols.
  Editing/undo in one plan can't rewrite another. Falls back to a full heal when there are no levels, a
  single plan origin, or an edit that couldn't be localised (so it never under-heals).
- **#3 hole on removal:** a deleted opening's position is noted as dirty, so its plan re-heals and the wall
  re-closes around the (now removed) break.

### Caveats
- `#1` is definitively addressed by scoping. `#2`/`#3` target the **copied-plan / shared-identity**
  hypothesis (matches your #2 note) + the global-heal removal; the exact `#2` trigger should be confirmed
  with a live repro on the new build, since the reactor/heal path is event- and idle-driven and can't be
  exercised headless.
- Masonry pattern is `ANSI31` at scale 12 (universally available, clearly distinct from `AR-CONC`); easy
  to swap for a brick pattern (e.g. `AR-B816`) if preferred.

---

## Round 3 — section composition (all in `SectionGenerator.cs`; CCSTAIRSEC untouched)

- **Stair — no bold, no shift, once.** `DrawFolded` no longer uses the bold layer; the whole stair is drawn
  on `A-SECT` at **one normal lineweight** — cut flights get the AR-CONC hatch, the beyond flight uses the
  **HIDDEN** linetype (distinction by hatch/linetype, not weight). The stair is inserted at the **stair
  centerline ∩ section line** (`along0 = pl.Along(intersection)`), removing the leftward min-projected
  shift. Still rendered exactly once (per stair, at its home level).
- **Walls minus beams.** `WallTopProfile` splits each wall cut span where a beam sits over it and lowers
  the wall top to the **beam underside** there — a Boolean subtraction, so no wall lines show behind a
  beam. The beam fills `[beam-bottom, top]`; the wall fills `[ffl, beam-bottom]`; no overlap, no gap.
- **Draw order + hatch behind.** Cut **outlines** are now drawn **inline** in order (foundation → walls →
  columns → beams → slabs → parapet → stair → openings); **hatches are deferred** to `HatchCuts()` and sent
  to the bottom, so fills never cover linework.
- **Slabs.** Read from `SLAB` objects (`CutSpans` of the real boundary, true thickness, AR-CONC) — kept
  from round 2. If a slab still doesn't appear, its stored level index must match a defined `Level`.
- **Hatch by material (unchanged):** walls/parapet → masonry (`ANSI31`); columns/beams/slabs/footing /
  stair-waist → `AR-CONC`.
