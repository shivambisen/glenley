# Cross-cutting — Architect Brain (opt-in "think like an architect" mode)  [Phase 6]

A **brain-icon toggle** in the chat palette that switches Carson into an **architectural-reasoning
mode**. When on, it evaluates design questions — *"where should the staircase go?", "is this a good
spot?", "is circulation possible from every room and the stair?"* — using **explicit rules +
quantified analysis**, and gives reasoned recommendations. Shared by Phase-6 stages (25–28). Read first.

> **Doctrine stance (the first sanctioned design judgment).** The Architect Brain is **advisory,
> opt-in, and confirm-gated**:
> - **Advisory, not generative** — it recommends, ranks, and critiques; it does **not** auto-redesign
>   a plan. Any placement it proposes goes through a **dry-run → the user confirms → the executor
>   places it deterministically**.
> - **Grounded, not vibes** — every recommendation cites the **rule** it applied and the **measured
>   value** it checked (reachable? clearance? adjacency?), so advice is explainable and verifiable.
> - **Off by default** — normal mode stays the deterministic executor/finder. The brain is a mode you
>   turn on.

---

## 1. The toggle & persona
- A **brain icon** in the chat palette toggles Architect Brain on/off (persisted per session).
- On → swap in the **architect persona** (system prompt) + load the **rules KB** (§2) + enable the
  **analysis tools** (§3). Off → plain executor/finder.
- The brain always works from the **real plan** via the Stage-16 reader (cross-xref) — it reasons
  about the actual drawing, never a hallucinated one.

## 2. Architectural rules knowledge base (§2)
A structured, editable KB the brain reasons over (extend, don't hard-code):
- **Staircase placement:** reachable from the main entrance; near the circulation core; min width /
  headroom / landing clearance; not blocking primary rooms or windows; **stacks vertically** across
  floors in multi-storey.
- **Circulation:** every room reachable from the entrance without passing *through* a private room
  (except en-suite); corridor min widths; no dead-ends; the stair reachable on each floor.
- **Adjacency:** kitchen near dining; toilets not opening directly into kitchen/dining/living (need a
  lobby); bedrooms grouped/private; wet areas stacked vertically; public→private buffering from entry.
- **Offsets / setbacks / clearances:** plot setbacks (front/side/rear) if a site boundary exists;
  wall offsets; furniture + door-swing clearances; column-grid alignment.
- **Room sizes & daylight:** min area/dimension per room type; habitable rooms get external
  walls/windows (no internal bedrooms); ventilation for kitchens/toilets; orientation preferences.
- **Structural:** columns on a grid, aligned across floors; walls align to grid; spans within limits.

## 3. Analysis engines (deterministic — feed the brain quantified findings)
- **Circulation / connectivity:** build a graph (entrance ↔ corridors ↔ rooms ↔ stair via doors);
  check reachability from entrance + stair to every room, path widths, dead-ends, room-through-room.
- **Placement scoring:** score a candidate location (stair/room/element) against the rules —
  reachability, centrality, clearance, grid alignment, vertical stacking, not blocking openings.
- **Adjacency check:** desired adjacency matrix per building type (from the Phase-2 taxonomy) vs the
  actual plan → list violations.
- **Clearance / offset checks:** setbacks, wall offsets, door swings, furniture gaps.

These are deterministic and reuse Phase-2 (rooms/adjacency/circulation concepts) + the Stage-3 wall
graph. The LLM reasons over their **numeric output**, not raw geometry.

## 4. The advisory loop
For a design question (brain on):
1. **Read** the plan (Stage-16 reader).
2. **Analyse** (run the relevant §3 engines).
3. **Apply** the §2 rules.
4. **Recommend:** a verdict + *why* (cite rule + measured value) + pros/cons + alternatives.
5. **Optional propose:** offer ranked candidate placements as **dry-run ghosts** (e.g. 2–3 stair
   positions with scores) — nothing built.
6. **Confirm → act:** on the user's pick, hand to the **executor (Stage 17)** to place it
   deterministically. Proactive critique is allowed ("this stair blocks circulation to bedroom 2").

## 5. Stages
25 toggle + persona + rules KB → 26 circulation/connectivity analysis → 27 placement scoring +
adjacency + clearances → 28 advisory loop + propose-and-place (confirm-gated).
