---
name: stage-implementation
description: Implement a numbered Carson stage prompt end-to-end (design on existing seams, build, eval-prove acceptance, document, single commit, STOP). Use whenever the user pastes a "# Stage NN — …" prompt.
---

# Implementing a Carson stage

The user pastes a stage prompt containing: a Goal, references to plan docs, a `Build:` list,
`Non-goals`, `Acceptance`, and a `Checkpoint:` line with the EXACT commit message. Deliver
exactly that — nothing more.

## Procedure

1. **Read the references first.** The stage prompt names sections of `ai-controller.md` /
   `plan-ingestion.md` — read them, plus CLAUDE.md's architecture map. List which EXISTING
   engines the stage must reuse (the prompt's "Reference:" line names the stages to reuse).

2. **Survey the exact APIs before designing.** Grep/read the concrete signatures you will call
   (`WallBuilder.CreateAxis`, `OpeningStore.FindHostWall`, `RoomStore.Save`,
   `ColumnCommands.PlaceColumn`, `PresetRouting.Resolve`, `Checkpoints.Take`,
   `IngestClassifier.Classify`, …). Never re-implement an engine that exists; every stage is
   mostly PLUMBING between existing seams. If a needed helper is `private`, prefer adding an
   `internal` overload over duplicating logic.

3. **Design for headless testability.** Split each feature into (a) a pure core over plain data
   — classifiers, parsers, planners, geometry — and (b) a thin command/db shim. The acceptance
   criteria must be assertable by the eval harness without a GUI. If the feature needs sample
   input, put the sample in ONE shared static table used by both a `CC…TEST` command and the
   eval (pattern: `SingleLineSample`, `ImageSample`).

4. **Implement.** Follow CLAUDE.md conventions (flat `CarsonCore` namespace, rationale-style
   doc comments, teach-the-fix error messages, `Txn.Run`, reactor suspend/heal-once, transient
   overlays try/catch'd for headless, `CarsonApp.Headless` guards on prompts).

5. **Extend the eval** (see the `eval-harness` skill). Add cases that assert the stage's
   Acceptance bullets literally — counts, names, widths, notes text. Pure cases run anywhere;
   drawing-mutating cases gate on the synthetic model and build at a fresh far offset.

6. **Verify**: `dotnet build src\CarsonCore\CarsonCore.csproj -v q` → 0 warnings. Bump
   `<Version>` to `0.<stage>.0`. `.\eval\run-eval.ps1` → must print `HEADLESS EVAL: GREEN` and
   `Carson Core loaded v0.<stage>.0` (a stale version = old DLL loaded — rebuild). Never claim
   done without a green run.

7. **Document**: README command-table rows for new commands, a `## <Stage title> (Stage NN)`
   section ending with a `Test:` paragraph, layout-tree entries for new files. Update the
   "Not yet implemented" tail.

8. **Commit** with the EXACT message from the stage's `Checkpoint:` line, via a message file:
   `git add <files>; git commit -F <msgfile>`. If the stage says "per feature, e.g. 'stage 19a:
   …'", make one commit per Build bullet as you finish it instead.

9. **Report and STOP.** Lead with: commit hash, build clean at vX, eval PASS n/n GREEN, restart
   AutoCAD + NETLOAD note. Then one paragraph per Build bullet (what + where), then the
   acceptance evidence. Do NOT begin the next stage.

## Hard rules

- Respect `Non-goals:` literally — scope creep into the next stage's territory gets reverted.
- If the stage prompt conflicts with observed reality (API doesn't exist, doc is stale), do the
  closest faithful thing and call out the deviation in the report — don't silently reinterpret.
- New CC commands: unique names (duplicates silently kill registration), `[assembly:
  CommandClass(typeof(...))]` in the new file, row in the README table.
