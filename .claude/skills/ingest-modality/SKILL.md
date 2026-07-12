---
name: ingest-modality
description: Build or extend a plan-ingestion modality on the Stage-21 pipeline (source → SourceShapes → classifier rules → CandidateModel → dry-run review → build → verify). Use for Stage-24-style readers, new classifier rules, or ingest bug fixes.
---

# Ingestion modalities (Stage-21 pipeline)

Principles from `plan-ingestion.md` (binding): **faithful reconstruction, not redesign** and
**understand before act** — interpret → ghost dry-run → user confirms/fixes → build. Never
fabricate, never drop source geometry (flag it), never delete the source, nothing builds until
accepted, a rejected candidate leaves NOTHING behind.

## The pipeline (all in `src/CarsonCore/Ingest/`)

```
source entities/image
  → List<SourceShape>                      pure snapshots (From(tr, ent) skips Carson objects)
  → IngestClassifier.Classify(shapes, cal, modalityRules)
       modality rules run FIRST, then the shared core rules, then the AiAssist hook,
       leftovers → model.Unclassified ("N entities unclassified — review", never dropped)
  → CandidateModel (staging only)          Candidate {Kind, Confidence, Status, SourceIds,
                                            Path/Center/Width/Role/Family/Name/RoomType, Note}
  → IngestSession.Current + IngestOverlay.Show   ghosts: yellow pending / green accepted /
                                            magenta active; label = id + confidence
  → CCINGESTREVIEW                          accept / reject / fix (width, retype) / bulk All
  → IngestBuilder.Build(m)                  checkpoint → walls → columns → openings → ONE
                                            HealAll → rooms (Stage 9) → furniture → VERIFY pass
                                            that re-reads the db and reports per kind
```

Calibration: `Calibration.Factor` = mm per source unit (NOD-persisted, `CCCALIBRATE`).
Candidate geometry stays in SOURCE units; rule thresholds convert via `ctx.Mm()` / `ctx.Src()`;
the build multiplies by the factor about (0,0). The image modality instead normalizes the
drawing itself to real mm and uses factor 1.

## Writing a modality rule (`IIngestRule`)

- Keep it **pure over SourceShapes** — no database, no Editor. That is what makes it
  eval-testable headlessly, which is what makes the stage's acceptance provable.
- `ctx.Free` = unconsumed shapes; `ctx.Consume(s)` everything your rule claims (partial claims:
  leave the shape visible for review rather than half-vanishing it — see WallPairRule).
- Confidence discipline: explicit user selection ≈0.85; strong multi-signal ≈0.7–0.8; symbol/
  keyword ≈0.5–0.65; AI-assist suggestions are CAPPED at 0.6 and noted. `Note` must say WHY
  ("paired faces 230 mm apart, wall-ish layer") — it is the user's review evidence.
- Reuse before writing: `SingleLineNetworkRule` already does centerline graphs (crossing/T
  splits, node snapping, collinear GAP BRIDGING → opening sites, planar faces via the
  angular-sweep walk — interior faces CCW positive, outer negative — chains through
  T-junctions, dimension thickness-override + length verification into `model.Notes`, loop
  rooms inset by half wall width, label naming via `RoomTextRule.Match`). Stage 23 feeds it
  AI-vectorized centerlines; a DWG-adoption modality can feed it exploded centerlines, and use
  the core `WallPairRule` for double-line sources.
- Point-classification rules that run AFTER a geometry rule should DEDUPE against existing
  candidates and *confirm* (bump confidence + note) rather than duplicate — see
  `ImagePointsRule` openings.

## Build-step facts

- Order is fixed: walls → columns → openings (`FindHostWall` sees the just-created masters) →
  one `WallHealer.HealAll` → rooms → furniture. Openings from swing arcs carry the chord in
  `Path` so the build shifts the centre half a width off the hinge; gap openings have the gap
  centre already.
- Rooms WITH a boundary build headlessly from that boundary VERBATIM — it is already the
  faithful room-side loop (door gaps were bridged before the face walk, so it runs straight
  across openings). Do NOT run `RectifyAtOpenings` on it: that repairs a *view-traced* dent and
  would eat a real corner near a door (diagonal spike, lost area). Only the seed-only rooms,
  which really do trace (interactive), get rectified — headless they get a teach-the-fix
  `BuildError`.
- The verify pass re-reads everything it claims (masters/records by id) — keep that when
  adding kinds; pending candidates are skipped and reported, rejected ones never reach `Plan`.

## Acceptance/test pattern

- ONE shared coordinate table (or canned JSON) drives both the interactive `CC…TEST` command
  and the eval cases — they must never drift apart (`SingleLineSample`, `ImageSample`).
- Eval: pure classification cases (exact counts, widths, names, notes text, fail-closed
  parses) + one build case at the next free far offset (x≈60000) asserting db state, with
  `IngestBuilder.Build(m, takeCheckpoint: false)`. See the `eval-harness` skill.
- New commands follow the existing set (`CCINGEST*`, `CCTRACE*`, `CCFROMIMAGE`): headless
  guards on prompts, listing printed after classify, "nothing is built until you accept" in
  the output text.
