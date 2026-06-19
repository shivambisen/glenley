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
| `CCWALL` | Draw a continuous double-line wall. Options at the start prompt: `Width` (presets **200 / 150** + free value), `Exterior`/`Interior` (layer role), `Axis` (draw centerline), `Hatch` (solid poché). Pick points polyline-style; Enter to finish. |
| `CCWALLINFO` | Pick a wall (or a healed network) → print its stored width + centerline (proves the data round-trips). |
| `CCHEAL` | Corner healing / junction cleanup: rebuild all walls into a clean network — same-role walls union (L/T/cross corners merge), interiors butt the exterior shell. |
| `CCWALLEXPLODE` | Convert selected wall(s) to plain `Line` entities (drops the smart data — opt-in, one-way). |

## Data model

Each wall is defined by its **centerline points + width + layer role + id**, stored in a
named-object dictionary (`CARSON_WALLS`) — authoritative and independent of the drawn geometry,
so a wall is fully reconstructable from data alone and survives healing. Drawn entities carry
`CARSON_WALL` XData linking back to that record (full record on a wall outline; member-id list
on a healed network; back-reference id on centerlines/hatches).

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
   ├─ WallData.cs              # wall record + XData (read/write/resolve)
   ├─ WallStore.cs             # authoritative NOD-backed wall store
   ├─ WallBuilder.cs           # centerline+width → double-line geometry
   ├─ WallCommands.cs          # CCWALL / CCWALLINFO / CCWALLEXPLODE
   ├─ WallHealer.cs            # CCHEAL (region union/subtract)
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

Columns, openings (doors/windows), patterned hatching, annotation/dimensions, and any AI.
