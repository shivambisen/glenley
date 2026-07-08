---
name: eval-harness
description: Run or extend Carson's eval suite (CCEVAL / eval\run-eval.ps1) — case structure, group gating, far-offset build cases, and the accoreconsole quirks. Use whenever verifying work or adding regression/acceptance cases.
---

# The eval harness

`src/CarsonCore/Ai/EvalHarness.cs` + `eval/run-eval.ps1`. Every stage and every engine fix that
can be asserted headlessly gets cases here — a green run is the ONLY accepted proof of done.

## Running

```powershell
dotnet build src\CarsonCore\CarsonCore.csproj -v q     # runner loads load\CarsonCore.dll
.\eval\run-eval.ps1                                     # exit 0 + "HEADLESS EVAL: GREEN"
```

- Check the `Carson Core loaded vX.Y.Z` line — a version older than the csproj means AutoCAD
  holds the load\ lock or the build didn't run; rebuild with AutoCAD closed.
- Inside AutoCAD: `CCEVAL` runs the pure groups on any drawing; the model groups **skip
  themselves** on real drawings (they only run where `WallBuilder.EnumerateMasters` is empty).
- Results also land in `%TEMP%\cceval-results.txt`; the runner's log is
  `%TEMP%\cceval\cceval-out.log` (UTF-16).

## Case anatomy

```csharp
Case(r, "area: short name -> expected outcome", () =>
{
    ... act ...
    return Expect(condition, $"diagnostic with actual values");   // null = PASS
});
```
- The check returns `null` to pass, a diagnostic string to fail; thrown exceptions fail with
  the exception text. Put ACTUAL values in the diagnostic — failures must be debuggable from
  the log alone.
- Fail-closed cases: call the API with garbage and `catch (InvalidOperationException) { return
  null; }` — reaching the end means it wrongly accepted.

## Groups and ordering (in `Run()`)

1. `PureCases` — parser/guardrail/registry checks, no drawing state.
2. `IngestPureCases`, `TracePureCases`, `ImagePureCases` — Stage 21/22/23 logic over hand-made
   `SourceShape` lists (pure — this is why classifier logic must not touch the db).
3. `ModelCases(r) : bool` — builds the SYNTHETIC model (Ground level + 8000×6000 EXT rect +
   INT wall at x=4000 + a stair; later a second stair at (7500,500)) **only in a blank
   drawing**, returns false (and Skips) otherwise. Resolver assertions are exact counts.
4. Build cases (`IngestBuildCases`, `TraceBuildCase`) — run only when the synthetic model was
   built, and place their geometry at FAR OFFSETS so nothing collides:
   x≈20000 (Stage 21), x≈40000 (Stage 22). **Next free slot: x≈60000.** After building, they
   verify by RE-READING the db (`WallBuilder.GetMaster`, `OpeningStore/RoomStore/ComponentStore
   .LoadAll`) — never by trusting the report string alone (though asserting key report phrases
   like "built and verified" is good too).
   Call `IngestBuilder.Build(m, takeCheckpoint: false)` in eval cases.

New cases: add to the matching group; new groups: wire into `Run()` and keep the
one-comment-per-group numbering. Later cases may depend on earlier ones' state within a group
(the resolver group adds a second stair mid-way — order matters; keep such dependencies local
and commented).

## Headless quirks (why the runner looks the way it does)

- Interactive subsystems are skipped under accoreconsole via `CarsonApp.Headless` — one of them
  recurses into an **uncatchable StackOverflow** at NETLOAD. Anything you add to `Initialize()`
  that touches reactors/UI must go below the Headless gate.
- accoreconsole **lingers after `_.QUIT`** with all work done — the runner waits 180 s, kills
  stragglers, and judges by the log's verdict line, not the exit.
- No graphics pipeline: transient overlays must be try/catch no-ops; `Editor` prompts hang —
  eval cases call library APIs directly, never commands that prompt.
- No real project/manifest: `Checkpoints.Take` may no-op or report failure — that's why build
  cases pass `takeCheckpoint: false`.
