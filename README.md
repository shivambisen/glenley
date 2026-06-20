# Carson Core

An AutoCAD plugin for YQArch-style architectural drafting (metric / millimetres).

- **Target:** .NET Framework 4.8, x64
- **AutoCAD:** 2024 (managed API: `AcMgd`, `AcCoreMgd`, `AcDbMgd`)
- On load it writes `Carson Core loaded` to the editor.

## Commands

| Command | What it does |
|---------|--------------|
| `CCPING` | Liveness check → `Carson Core alive`. |
| `CCTESTLAYERS` | Ensure the standard layers exist (idempotent, non-clobbering). |
| `CCGRID` | Draw a structural axis grid: numbered verticals (1,2,3…), lettered horizontals (A,B,C…), bubble tags, on the `AXIS` layer. Walls/columns OSNAP to intersections. |
| `CCWALL` | Draw a wall. Options at the start prompt: `Width` (presets **200 / 150** + free value), `Exterior`/`Interior` (layer role), `Hatch` (poché flag). Pick points polyline-style; Enter to finish. The centerline you pick is the editable **master**; the double-line faces are generated from it. |
| `CCWALLINFO` | Pick a wall centerline (or a column) → print its stored width + centerline / column params. |
| `CCWALLHEAL` | Force a re-clean of every wall (manual fallback + test hook). |
| `CCCOL` | Place a column (Rectangular/Round, size from prompts) on `COLS`, optional poché. Walls read cleanly around it. |
| `CCWALLEXPLODE` | Strip the Carson data from selected entities → plain, non-reactive geometry (opt-in, one-way). |

## Reactive walls

The **centerline polyline is the editable master** (on the `CENTERLINE` layer, carrying
`CARSON_WALL` AXIS XData: id, role, width, flags). The visible **double-line faces are derived**
— regenerated from all masters by healing: same-role walls are boolean-unioned (L/T/cross corners
merge cleanly), the exterior shell is subtracted from interior partitions, and every column is
subtracted so walls read cleanly around them. The union is exploded into plain face *lines*
(tagged FACE) on the role layer.

A **reactor** (`WallReactor`) listens to the active database's `ObjectModified`/`ObjectErased`
events; when one of *our* objects (anything with `CARSON_WALL` XData) is moved/stretched/erased it
coalesces the change to the next `Application.Idle` and re-heals — with a re-entrancy guard so its
own regeneration never re-triggers it, and an XData check so foreign entities are never touched.
A wall/column is fully reconstructable from its master entity alone (geometry + XData).

## Layout

```
carson_2/
├─ CarsonCore.sln
├─ README.md
├─ load/                       # build output is copied here for NETLOAD (git-ignored)
│  └─ CarsonCore.dll
└─ src/CarsonCore/
   ├─ CarsonCore.csproj
   ├─ CarsonCommands.cs        # IExtensionApplication + CCPING + CCTESTLAYERS
   ├─ Config.cs                # units, wall presets, scales
   ├─ LayerStandards.cs        # layer → ACI + linetype; non-clobbering EnsureLayer
   ├─ Txn.cs                   # transaction + model-space append helpers
   ├─ GeometryUtils.cs         # offset / intersection / miter / polyline helpers
   ├─ WallXData.cs             # XData schema: axis / face / column (read/write)
   ├─ WallBuilder.cs           # offset/outline math + axis-master creation
   ├─ WallHealer.cs            # regenerate faces (region union/subtract + explode)
   ├─ WallReactor.cs           # auto-heal reactor (modified/erased + Idle, guarded)
   ├─ WallCommands.cs          # CCWALL / CCWALLINFO / CCWALLHEAL / CCWALLEXPLODE
   ├─ Columns.cs               # CCCOL + column XData
   └─ Grid.cs                  # CCGRID
```

## Build

> **Close AutoCAD before building.** Once you have NETLOADed `CarsonCore.dll`, AutoCAD holds
> a lock on it. A rebuild while AutoCAD is open cannot overwrite the loaded copy — the build
> still succeeds, but the post-build copy to `load/` is **skipped with a warning** instead of
> failing. Close AutoCAD (or restart it) to pick up a fresh build.

Use the Visual Studio 2022 MSBuild (it has the .NET Framework 4.8 targeting pack):

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    CarsonCore.sln -p:Configuration=Release -p:Platform=x64
```

The compiled DLL lands in `src\CarsonCore\bin\x64\Release\CarsonCore.dll` and is copied to
`load\CarsonCore.dll`.

## Load & run in AutoCAD

1. Start **AutoCAD 2024** and open (or create) any drawing.
2. Type `NETLOAD` at the command line and press Enter.
3. In the file dialog, browse to **`load\CarsonCore.dll`** and click **Open**.
   - You should see `Carson Core loaded` printed to the command line.
4. Type `CCPING` and press Enter.
   - You should see `Carson Core alive`.

> **Tip:** If `NETLOAD` is blocked by security settings, set the system variable
> `SECURELOAD` to `0` (or add the `load\` folder to the **Trusted Locations** via the
> `TRUSTEDPATHS` variable / *Options → Files → Trusted Locations*), then retry.

## Not yet implemented

Openings (doors/windows), patterned hatching, annotation/dimensions, and any AI.
