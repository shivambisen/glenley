---
name: new-ai-tool
description: Add or change a tool in Carson's AI ToolRegistry (typed LLM tools the executor calls) — schema, routing, guardrails, honest reporting, xref routing, eval coverage. Use when the palette AI needs a new capability or a tool misbehaves.
---

# Adding / changing an AI tool

Tools live in `src/CarsonCore/Ai/ToolRegistry.cs`: `Definitions()` returns the Anthropic tool
schemas, `Execute(name, JsonObject args)` routes to a private handler, `IsMutating(name)` uses
the `NonMutating` set. Tools are the ONLY way the model changes the drawing.

## Guardrails (eval-enforced — violating any of these turns the suite red)

- **No free-draw tools.** Nothing named or shaped like draw_line / draw_polyline / draw_text /
  insert_block / raw entity access. Tools wrap Carson ENGINES (walls, openings, rooms, stairs,
  sections, components, LISP regions) — never raw geometry.
- Unknown tools must return `error: … not registered …` (fail closed).
- Destructive/code-applying tools are **confirm-gated** (`apply_lsp_edit` requires
  `confirm=true`; follow that pattern for anything comparable).
- Classify the tool correctly for the mutation gate: reads/resolvers go in `NonMutating`;
  everything else is mutating (drives the pre-turn checkpoint + Apply/Reject preview).

## Handler checklist

1. **Parse args defensively** with the local `Num`/`Str`/`Pts` helpers; defaults from
   `Config.*`; validate types against `TypeCatalog` and return the catalog keys in the error.
2. **Route picks over floor xrefs** (Stage 13): try the host db; if the target isn't there,
   `ProjectEdit.HitTest(tr, db, pt)` → if hit, subtract `hit.Offset` and operate inside
   `ProjectEdit.EditFloor(hit.AbsPath, (t, d) => …)` / `ReadFloor`. Report WHICH file was
   touched ("placed in 2bhk-L0.dwg; the xref reloads automatically").
3. **Reactor discipline**: `WallReactor.Suspend()` → `Txn.Run` writes → `Resume()` →
   `WallHealer.Heal()`/`HealAll` once → `WallReactor.Start()`.
4. **Report honestly.** State what VERIFIABLY happened, with counts read back from the db —
   never echo intent. If an operation replaces prior state, say so ("REPLACED the room's N
   existing item(s)"). If nothing changed, say that.
5. **Errors must teach.** Include the recovery in the message: which parameter to pass
   ("pass corners:[[x,y],…] host coords"), which tool to use instead, what coordinate space is
   expected (HOST coordinates). The executor's self-correction quality equals the error text.
6. **View-independence.** Never rely on what's on screen; prefer stored records (RoomStore,
   SectionStore, XData markers). If a view-based API is unavoidable (TraceBoundary), retry
   inside a temporary zoom (`ZoomedRetry` pattern in ToolRegistry) and restore the view.

## Schema (`Definitions()`)

- `Def(name, description, params…)` — the description is model-facing documentation: say when
  to use it, the coordinate space, and the failure modes. Update descriptions when behaviour
  changes; a stale description IS a bug (the model acts on it).
- Keep names snake_case verbs (`place_component`, `delete_objects`); accept common aliases
  inside handlers where users/models plausibly vary (kind aliases: furniture→component,
  view/elevation→section).

## After the change

- If the palette's system prompt (`AgentPalette.SystemPrompt`) documents tool behaviour that
  changed, update it — but remember: prompt text supports the tool, it never substitutes for
  fixing the tool.
- Add eval coverage: registry cases for guardrails/classification; resolver/model cases when
  outcomes are assertable on the synthetic model (see `eval-harness`).
- README's tooling docs if user-visible. Build 0 warnings + eval GREEN before reporting.
