# Cross-cutting — AI Controller ("Cursor for AutoCAD")  [Phase 4]

The AI layer that turns Carson into **Cursor for AutoCAD**: a chat/agent inside the plugin that
executes natural-language requests — "create a column layout", "section through the stair core",
"label this floor", "**change the 4th-floor staircase**" — by orchestrating the deterministic CC
commands from Stages 0–12, and, when a request is outside the tool vocabulary, by editing the
canonical `.lsp` directly. Shared by all Phase-4 stages (13–20). Read first.

> **Doctrine:** the AI is an **EXECUTOR / CONTROLLER, not a designer.** It routes, parameterizes,
> sequences, and edits — it never invents plan-level layouts or free-draws geometry. Every change
> flows through a deterministic engine or a tracked, reviewable `.lsp` edit. Ambiguous → it asks,
> it does not guess.

---

## 1. Where it runs
In-process, in the plugin, as a **WebView2 chat palette** (like old Carson). Port `Server.cs`
(LLM bridge + prompt caching) and `LlmAuth.cs` (provider toggle: subscription default / API key).

## 2. Project & file model — **xref-per-floor**  (decision)
Split the building into multiple DWGs linked by xref:
- **one file per FLOOR** — `floor-1.dwg`, `floor-2.dwg`, …
- **shared COMPONENT files** — `stair-core.dwg`, `lift-core.dwg`, `structural-grid.dwg` — xref'd
  into the floors that use them;
- a **HOST/coordinator** file that xrefs the floors for the combined section/elevation.

A **Project Manifest** (JSON in the project folder, mirrored in the NOD) maps
`floors → files → levels (FFL/height)`, `components → files`, and the host. The manifest **plus the
levels model (Stage 12A)** is what lets the target finder answer *"which file?"*.

> **Tradeoff (flagged):** xref adds cross-file reads for sections/selection and makes reactor
> scoping per-file, but it gives real *files* (Cursor-like), scales to large buildings, and isolates
> edits per floor. **Coupling:** make Stage 12A's levels model **file-aware** (a level maps to a
> file + origin, not just a region in one DWG) so the Stage-12 section generator reads across xrefs
> without a later rewrite.

## 3. The Building Index  (Cursor's "codebase index")
A persistent index of every CC object across all files:
- **structural:** `{ handle, file, level, type (wall/column/beam/room/stair/door/window/…), layer,
  room, bbox, XData params, provenance(lspBlockId + lineRange) }`
- **semantic:** a short text description per object/view, embedded for NL retrieval.

Built by scanning the project's files (open / side-load DBs) and reading XData; kept fresh
incrementally (a reactor marks index entries dirty; rebuild on demand). This is the substrate for
retrieval and the target finder.

## 4. The Target Finder / Resolver  (**the beast**)
Resolves an NL reference to concrete targets. Steps:
1. **Parse** the reference: location (floor/level, room, grid axis), object type, named view, action.
2. **Scope → file(s):** "4th floor" → level 4 → floor file via the manifest; a shared part ("stair
   core") → its component file.
3. **→ objects:** query the index for matching handles in those files.
4. **→ code region:** via **provenance**, map objects → the `.lsp` block / line-range that drew
   them (only needed for the LISP path).
5. **Disambiguate:** 0 matches → ask; >1 → rank by current selection / recency / context, else ask.

Returns `Target { files[], handles[], lspRegions[], confidence }`.

## 5. Two execution paths
- **TOOL-CALL (primary):** the AI calls CC commands exposed as tools (`create_column_layout`,
  `draw_section`, `draw_elevation`, `label`, `furnish`, `swap_type`, `add_door`, …). Structured,
  validated, safe. Used for anything expressible as a command.
- **LISP-EDITORIAL (fallback):** when a request is outside the tool vocabulary, the AI edits the
  relevant **`.lsp` region** (located by the target finder) via **SEARCH/REPLACE diff blocks**
  (atomic line editor), then **idempotently reloads**. Requires a **per-file canonical `.lsp` +
  provenance tracking** (block ids ↔ created handles) — the old repo's atomic-line-editor +
  `aai-tracked`/`aai-reset` groundwork.

The controller picks the path. **Every LISP edit goes through preview/diff + a checkpoint.**

## 6. Context model (Cursor parity)
- **@-mentions:** `@floor4`, `@component:stair-core`, `@room:kitchen`, `@view:section-AA`,
  `@handle:<id>`.
- **Rules file** (`.carsonrules`): project conventions (layer standards, naming, units, default
  sizes) injected as system context.
- **Retrieval (RAG):** relevant index entries + `.lsp` regions auto-attached within a token budget;
  tool-call results fed back into the loop.
- Conversation memory + **current selection / active file** as implicit context.

## 7. Safety, preview, checkpoints
- **Preview:** show proposed changes as a ghost/diff before applying; accept / reject.
- **Checkpoint:** snapshot (undo mark / saved state) before each AI edit; one-click restore.
- **Verify loop:** after executing, read back / VerifyDrawing; if no-op or wrong, self-correct
  (bounded retries) — the old self-test gate.
- **Guardrails:** no free-draw, no plan-level auto-design; deterministic commands + tracked `.lsp`
  edits only.

## 8. Cursor → CAD feature map
| Cursor | Carson AI (CAD) |
|--------|------------------|
| Codebase indexing | Building index over xref'd floor/component files (§3) |
| Semantic codebase search | NL retrieval → the target finder (§4) |
| `@file` / `@symbol` mentions | `@floor4`, `@component:…`, `@room:…`, `@view:…`, `@handle:…` |
| Agent / Composer (multi-file edits) | Executor brain: multi-step tool-call plans across files (§5) |
| Inline edit + diff/apply | Change preview (ghost/diff) + accept/reject; `.lsp` search/replace diff |
| `.cursorrules` | `.carsonrules` project conventions (§6) |
| Checkpoints / restore | Snapshot before each AI edit; restore (§7) |
| Chat with codebase context | Chat palette with context chips + command/verify log |
| Apply / reject | Apply runs the tool-calls / `.lsp` patch; reject discards |

## 9. Provider / auth / caching
Port `Server.cs` + `LlmAuth.cs`: provider toggle (subscription default, API key alt), prompt caching
(system + tools + incremental conversation), token accounting, latest Claude models.

## 10. Stage map (Phase 4)
13 project/xref/manifest → 14 LLM plumbing + chat palette → 15 executor brain (tool-call) → 16
building index → 17 target finder → 18 LISP-editorial fallback → 19 Cursor context & UX → 20
hardening & eval.
