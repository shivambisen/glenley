# Cross-cutting — Type Catalog & Swap (the YQArch "switch type" feature)

This is the headline interaction: **click an object → see the available types for its family →
pick one → it regenerates in place.** Doors, windows, and stairs all use it. It is introduced in
**Stage 4** (doors/windows) and reused in **Stage 6** (stairs). Read this before either stage.

## What a "type" is

A **parametric type definition** drawn procedurally — NOT an imported block. Examples:

- Door family types: `single-swing`, `double-swing`, `sliding`, `pocket`, `opening` (hole only).
- Window family types: `fixed`, `sliding`, `casement`, `double-casement`, `bay`, `pocket`, `opening`.
- Stair family types: `straight`, `L-shaped` (quarter-turn + landing), `U-shaped` (half-turn + landing).

Each type knows how to draw itself from a small parameter set (width, swing side, etc.) and shares
the same host/position data, so one can replace another without losing placement.

## The interface seam (define this in Stage 4)

```csharp
public interface IObjectType {
    string Family { get; }      // "door" | "window" | "stair"
    string Key { get; }         // "single-swing", "casement", "U-shaped", ...
    string Display { get; }     // shown in the swap dialog
    void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms); // procedural geometry
}

public static class TypeCatalog {
    static void Register(IObjectType type);            // add a variant = register one of these
    static IEnumerable<IObjectType> ForFamily(string family);
    static IObjectType Get(string family, string key);
}
```

- Stage 4 ships `ProceduralDoor*` / `ProceduralWindow*` implementations registered into the catalog.
- Stage 6 ships `ProceduralStair*` implementations.
- **Stage 8 (deferred)** adds a `PresetBlockType : IObjectType` backend that draws by inserting an
  imported block — registered into the **same** catalog. No change to swap logic.

## The swap interaction

- **Command `CCSWAP`** — prompt to pick an object → read its `Family` from XData → open a small
  modal dialog (WinForms/WPF) listing `TypeCatalog.ForFamily(family)` with the current type
  preselected → on OK, set the new type key in XData and **regenerate** the object in place
  (erase old geometry, redraw via the new `IObjectType.Draw`, keep host/position/size).
- **Right-click / double-click entry point** — register a context-menu entry (or a custom grip) on
  CC objects that runs `CCSWAP` on the picked object, so the user gets it "by clicking the window."
- **Command-line fallback** — `CCSWAP` also accepts a type keyword so it works without the dialog.

## Repair-aware edits (YQArch parity — apertures, Stage 4)

All of these keep the wall break + symbol consistent after the edit (regenerate from XData):

| Command | YQArch analog | Behavior |
|---------|---------------|----------|
| `CCWIDTH` | CW (change width) | change an aperture's width; re-cut the wall + redraw |
| `CCFLIP` | FZ (turn) | flip swing/hand or hinge side |
| `CCMOVEX` | VX (move & repair) | move object; heal the old host, cut the new position |
| `CCCOPYX` | CX (copy & repair) | copy object onto a wall; cut + draw at the copy |
| `CCMIRRORX` | RRX (mirror & repair) | mirror object; fix orientation + wall break |
| `CCDEL` | EW (delete & heal) | delete object; heal the wall break it left |

## Acceptance (whichever stage uses it)
- Place an object, run `CCSWAP` (and via right-click) → dialog lists the family's types →
  choosing one regenerates the object in place with the same host/position/size.
- Each repair-aware edit leaves the wall + object consistent (no orphaned breaks, no stray lines).
