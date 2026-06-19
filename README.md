# Carson Core

A minimal AutoCAD plugin. **Stage 0** does exactly one thing: load into AutoCAD and answer a
ping. No drawing, no layers, no geometry, no UI, no AI.

- **Target:** .NET Framework 4.8, x64
- **AutoCAD:** 2024 (managed API: `AcMgd`, `AcCoreMgd`, `AcDbMgd`)
- **Command:** `CCPING` → writes `Carson Core alive` to the command line
- On load it writes `Carson Core loaded` to the editor.

## Layout

```
carson_2/
├─ CarsonCore.sln
├─ README.md
├─ load/                       # build output is copied here for NETLOAD (git-ignored)
│  └─ CarsonCore.dll
└─ src/CarsonCore/
   ├─ CarsonCore.csproj
   └─ CarsonCommands.cs        # IExtensionApplication + CCPING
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

## Non-goals (Stage 0)

No drawing, layers, geometry, UI, or AI. Just load + ping.
