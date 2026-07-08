---
name: field-test-fix
description: Triage a user bug report or chat-palette transcript against Carson — trace every symptom to a deterministic tool/engine root cause and fix it there (prompt-only fixes are forbidden). Use when the user pastes a palette conversation or says something "still has problems".
---

# Fixing field-test failures

The user typically pastes a long chat-palette transcript (their messages + the AI's tool calls
and replies) plus a short complaint in informal English. Treat the transcript as the primary
evidence and the complaint as the index into it.

## Procedure

1. **Enumerate the symptoms.** Go through the transcript and list EVERY distinct failure, not
   just the one the user named: tools returning errors, tools reporting success while the
   drawing didn't change (worst class — silent lies), the model asking for info a tool should
   supply, the model faking an effect (e.g. collapsing a polyline to zero length instead of
   deleting), wrong geometry (unhatched section, stair outside the wall).

2. **Root-cause each symptom in the ENGINE, not the prompt.** For each one, reproduce the code
   path: which tool ran, which engine function, what did it assume that wasn't true? The user's
   standing rule: *"don't just change things in the internal prompt — make adequate changes on
   tool development too."* A prompt tweak may accompany an engine fix, never replace it.
   Recurring root-cause patterns already seen:
   - View-dependent APIs (`Editor.TraceBoundary`) failing off-screen → stored data first,
     explicit-corners fallback, zoomed retry.
   - A tool reporting an action it didn't verify → make the tool COUNT/RE-READ and report
     honestly (e.g. furnish "REPLACED the room's N existing item(s)").
   - Missing capability the model worked around dishonestly → add the real tool/kind (e.g.
     `delete_objects kind=section`) and forbid the workaround in the prompt.
   - Geometry heuristics too narrow (stair cut test requiring parallel flights) → widen the
     deterministic test, don't special-case in the prompt.
   - Blind parameters (stair `side`) → derive the default from drawing context (nearest wall).

3. **Check the Stage-13 routing.** Many "not found" failures are picks over a floor XREF: the
   tool must `ProjectEdit.HitTest` and route into the floor file (`EditFloor`/`ReadFloor`)
   with the offset subtracted. Any tool taking coordinates needs this path.

4. **Improve the error message while you're there.** Every error a tool returns must teach the
   model the correct next call (what parameter to pass, which tool to use instead). That is
   how the executor self-corrects.

5. **Add a regression eval case** when the fixed behaviour is assertable headlessly (guardrail
   refusals, resolver outcomes, classifier verdicts, honest-report strings). See `eval-harness`.

6. **Verify + report.** Build 0 warnings, `.\eval\run-eval.ps1` GREEN. Report symptom → root
   cause → fix, one line each, and remind: restart AutoCAD + NETLOAD. Do NOT commit unless the
   user asked.

## Reading the transcripts

- They are verbatim palette logs: `▶ tool_name {json}` lines are tool calls; the model's prose
  between them often reveals what it *believed*. A model "apologizing and retrying differently"
  usually marks the exact engine gap.
- The user's typing is fast and phonetic ("teh", "stare", "esref") — read generously, and map
  words to entities: "stare/staircase"→stair, "esref/xref"→floor reference file, "gf"→ground
  floor file, "section drawing"→SectionStore view + its SECTION-marked entities.
