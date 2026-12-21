# VR Mirror Tools — Build & Hook Installation

VR Mirror Tools uses a native x64 hook (`VMTHook.dll`) that attaches to SteamVR's `vrcompositor.exe` to capture raw pre-overlay D3D11 eye textures. Attachment is built into the main application: there is no manual injector step.

---

## Prerequisites

- **Windows 10 2004 or newer (x64)**
- **.NET 8 SDK**
- **Visual Studio 2022** with *Desktop development with C++* (or Build Tools for Visual Studio) and **CMake 3.20+**, plus **Git** (CMake fetches MinHook v1.3.3)

## Build

From a normal terminal in the repository root:

```bat
run.bat
```

On the first run, `VRMirrorTools.csproj` builds `VMTHook.dll` through CMake if it is missing, copies it next to `VRMirrorTools.dll`, then launches the app.

To build the pieces manually:

```bat
cmake -S CompositorHook -B CompositorHook\build -A x64
cmake --build CompositorHook\build --config Release
dotnet build VRMirrorTools.csproj -c Release
```

This produces:

- `CompositorHook\build\Release\VMTHook.dll`
- `CompositorHook\build\Release\VMTInjector.exe` (optional manual fallback)
- `bin\Release\net8.0-windows10.0.19041.0\VRMirrorTools.dll` and a bundled copy of `VMTHook.dll`

---

## How automatic attachment works

1. Start SteamVR and wait until `vrcompositor.exe` is running.
2. Launch VR Mirror Tools (`run.bat`) and choose **VR view (raw eyes)**.
3. For the Assetto Corsa third camera, select **Assetto Corsa (CSP center camera)** instead. See [Lua setup and cockpit sunlight fix](csp/VRMirrorCenterShot/README.md).

Every couple of seconds, while raw eye mode is selected, VR Mirror Tools checks which `vrcompositor.exe` is running and whether `VMTHook.dll` is already loaded in it. If not, it loads the DLL directly via `CreateRemoteThread`/`LoadLibraryW` — no external process and no terminal window. If SteamVR restarts, the new compositor PID is detected and the hook is attached again automatically.

Do **not** copy `VMTHook.dll` into a game's folder or replace a game's `openvr_api.dll`. The hook only touches `vrcompositor.exe`, outside the game's anti-cheat boundary.

---

## Troubleshooting

- **Same GPU adapter:** `vrcompositor.exe` and VR Mirror Tools should run on the same GPU. VR Mirror Tools selects the adapter reported by OpenVR automatically.
- **Elevation:** If SteamVR runs elevated (as administrator), run VR Mirror Tools at the same elevation, otherwise Windows blocks opening the compositor process.
- **Manual fallback:** If automatic attachment fails, run `CompositorHook\build\Release\VMTInjector.exe` (same user/elevation as SteamVR). It prints `[OK] Hook loaded into vrcompositor.exe`.
- **Logs:** `%TEMP%\VMTHook.log` shows hook activity; `%TEMP%\VRMirrorTools.log` shows app status.
- **Eye swap / resolution threshold:** In `CompositorHook\src\dllmain.cpp`, `IsCandidateEyeDesc` filters for `Width >= 800 && Height >= 800` to skip small notification/UI textures. If left/right eyes appear swapped in a specific game, swap `g_eyeTex[0]` and `g_eyeTex[1]` or toggle the source eye in the app.

## Portable settings

`settings.json` is stored next to the application (`AppContext.BaseDirectory`), not in `%AppData%`. Move the app folder to keep your settings portable.
