# VR Mirror Tools (VMT)

A lightweight OpenVR mirror and real-render window capture tool for streaming, recording and desktop viewing. It opens a clean **OUTPUT** window and a separate **Controls** window. The mirror works on its own. OBS or another recorder is optional.

## Run

On Windows 10 2004 or newer (x64), install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and [Visual Studio 2022 C++ build tools with CMake](https://visualstudio.microsoft.com/downloads/) (needed once to compile the native hook), clone the repository and double-click `run.bat`. The first build needs internet access for NuGet packages, [Valve’s OpenVR DLL](https://github.com/ValveSoftware/openvr/tree/v2.15.6) (verified by SHA-256) and MinHook (fetched by CMake).

`run.bat` builds `CompositorHook\build\Release\VMTHook.dll` automatically if it is missing, then bundles it next to the app.

VR Mirror Tools is launched manually by you: it does not register a Windows/SteamVR startup entry and does not start itself alongside SteamVR.

## Choose a source

In **Controls → Capture → Source**, choose a feed. The choice is saved immediately.

| Source | Output |
| --- | --- |
| Auto | Prefers the CSP camera, then game capture, then the VR mirror. |
| Assetto Corsa (CSP center camera) | Looks for a driving session and connects to the VRMirrorCenterShot shared texture. Stays black while waiting and reconnects after restart. No game DLL injection required. |
| VR view (raw eyes) | Uses the SteamVR raw eye hook before overlays, even while CSP is publishing. |
| OpenVR compositor (with overlays) | Uses the OpenVR mirror directly. Dashboards and notifications can appear on stream. |
| Game / app window | Captures a window you select. |

The third camera stays off when VMT is closed. Leave the Lua app active so it can receive commands. **Assetto Corsa** and **Auto** request the camera while VMT is running, even when no recording is in progress. **VR view**, **OpenVR compositor**, and window capture release it. If VMT crashes, the camera shuts down after 1.5 seconds without a heartbeat.

Enable **VMT_Camera** in Content Manager → Settings → Assetto Corsa → Python Apps before starting AC. Under **Assetto Corsa · spectator camera**, select **Render size** independently of the desktop window (640×360 through 2560×1440, default 1280×720), override game FOV (40–120 degrees), limit third-camera FPS (0 means uncapped), or toggle original scene lighting. The output FPS cap only limits the desktop window. Look for **Camera settings applied** to confirm the Lua app acknowledged the controls. In Auto, the panel appears when CSP supplies frames. **Show advanced settings** reveals additional controls for the current source.

See [CSP installation and the confirmed cockpit sunlight fix](csp/VRMirrorCenterShot/README.md).

### Tier 2: game eye color + real scene depth (`GameCaptureHook.dll`)

The generic D3D11 game hook (`GameCaptureHook.dll`) injects into a running game process, copies the game's final per-eye color textures plus its real scene depth into shared textures, and publishes their handles through `Local\VMT_GameCapture`. VR Mirror Tools picks them up automatically and runs a GPU depth-aware reprojection into a single centred mono camera at the midpoint of the eyes. It reprojects the primary (right) eye into a single centred mono camera and uses the other eye to fill pixels the primary eye cannot see, so spectators get a centred GoPro-style view with no stereo separation or parallax instead of one focus plane. Keeping one primary eye avoids mixing two slightly offset copies of head-locked HUD/UI overlays.

1. Start the VR game (Assetto Corsa, VRChat, or any D3D11 VR title) and enter VR.
2. Inject the hook into the game process: `run.bat --inject-game acs.exe` (or a PID), or `CompositorHook\build\Release\VMTInjector.exe --dll CompositorHook\build\Release\GameCaptureHook.dll --process acs.exe`.
3. Keep **Source** on **Auto**. When the app sees the shared capture it switches to it (the status line shows `Game capture: PID … WxH stereo depth`).

No hook is required to launch the game; inject after the game is running. Injecting into games is done at your own risk (some titles, including VRChat and Assetto Corsa with CSP, may restrict third-party injection or anti-cheat). The hook recovers near/far and reversed-Z from the game's projection matrix as it streams constant buffers; if distant geometry parallax looks off you can override them in **Game capture depth (Tier 2)** in the Controls window, with `--near` / `--far`, or with `GameNearZ` / `GameFarZ` in `settings.json` (0 = auto). The VR camera **View** / **Source eye** / **Center offset** controls do not apply in Tier 2 because the output camera is always the centred mono midpoint; use the **Camera rig** to offset or aim it. If no game capture is present the app falls back to the normal OpenVR mirror. Hook log: `%TEMP%\GameCaptureHook.log`.

### Clean path: real game camera window

For a true centred view with no reprojection or reconstruction artifacts, capture the game's own camera output as a window:

1. In the game, open its camera / stream / spectator output as a separate window (for example VRChat's camera window).
2. In VR Mirror Tools, set **Source** to **Game / app window (real render)**.
3. Open the window list, pick the game's camera window, and click **Start**.

This copies the real rendered frames with **Windows Graphics Capture**, so it needs no OpenVR runtime, tracking or eye data. **Zoom** and **X/Y** frame the captured image. The virtual culling mask also applies.

- **OpenVR compositor** requires a running OpenVR runtime with D3D11 mirror support, such as SteamVR. In **Auto**, **Filter out SteamVR overlays (Raw eye hook)** is enabled by default: VR Mirror Tools automatically attaches `VMTHook.dll` to SteamVR's `vrcompositor.exe` and reads the raw pre-overlay left/right eye textures. No separate injector step is needed, and SteamVR restarts are handled automatically. If you turn the filter off, the standard compositor mirror is used and SteamVR dashboards/overlays may appear in the output.
- **Game / app window (real render)** works independently of OpenVR using **Windows Graphics Capture**. Choose a window, then click **Start**. Zoom and X/Y adjust the existing image. This source has no VR tracking or eye data, but gives a true real render when you capture a game camera window.

Window mode starts black each session. Opening the list stops capture. Keep the captured window visible and unminimized. If the target closes, is minimized, blocks capture or stops supplying frames, the output goes black on detection. A stalled feed can take a few seconds to detect. Switching back to OpenVR requires your confirmation. Some apps silently return black frames or draw their own overlays inside the selected window.

## Adjust the camera live (OpenVR mirror)

These controls apply to the OpenVR eye mirror. Window capture shows the real window and only uses **Zoom**, **X/Y** and the virtual culling mask.

- **View:** **Center** sets the center offset to 100%. Pick the **Source eye** and reset nudges to aim from the midpoint. **Left eye** and **Right eye** start at 0%. **Stitch** and **Blend 50/50** show both eyes separated or mixed. Adjust focus distance and horizontal FOV while running.
- The mirror reprojects existing eye images onto one focus plane, so objects closer or farther away can shift, and silhouettes or areas seen by only one eye can show edge artifacts. Stitch and Blend can show seams or double images. For a true centre camera with no such artifacts, capture the game's own camera window as described above.
- **X/Y nudges** move the camera right/up and are saved per eye. Switch between output pixels and millimetres (±250 mm). Pixel values change with FOV, focus and output width.
- **Level now** saves your comfortable headset tilt. Use 0% **Horizon lock** to keep natural head tilt or 100% to keep the horizon level. Motion smoothing is independent.

### Camera rig (GoPro-style HMD child)

In OpenVR mode, **Camera rig (HMD child)** mounts the virtual camera on the headset. It follows the HMD's full 6 DoF motion and keeps its own local transform:

- **Offset X / Y / Z (mm):** right, up and forward from the HMD. The offset rotates with the parent, so it stays relative to the headset.
- **Aim Yaw / Pitch / Roll (°):** local rotation offsets relative to the HMD.
- **Limit X / Y / Z and Yaw / Pitch / Roll:** symmetric constraints that clamp each offset axis. Moving a limit below the current offset clamps the offset too.

Use **Horizontal FOV** in **VR camera** to set the lens field of view (zoom). All rig settings persist in `settings.json`.

### Virtual culling mask

**Virtual culling mask** limits rendering to a centered shape in the OUTPUT window. Enable it, then choose:

- **Shapes:** Square, Rectangle (3:2), Triangle, Circle, Pentagon, Hexagon.
- **Camera frustum shapes:** 16:9, 21:9 and 4:3 aspect-locked viewports.
- **Window sizing:** **Fit** keeps the whole shape visible inside the window; **Fill** scales it uniformly until it covers the window (cropping at the window edges).
- **Mask size:** 10–200% around the center.

Pixels outside the mask stay black and are skipped by the shader; drawing is also scissored to the shape's bounding box. The mask applies to both OpenVR and window capture sources. It is an output-stage optimization, so it reduces VMT's own shading work; it does not make the VR game render fewer pixels.

Double-click **OUTPUT** to toggle borderless. **F12** saves a PNG to `Pictures\VRMirrorTools`. To record, select **VR Mirror Tools - OUTPUT** in your recorder and keep it unminimized.

## Portable settings and logs

Settings are portable and live in `settings.json` next to the app (`bin\Release\net8.0-windows10.0.19041.0\settings.json` when launched with `run.bat`). Nothing is written to `%AppData%`.

- App log: `%TEMP%\VRMirrorTools.log`
- Hook log: `%TEMP%\VMTHook.log` and `%TEMP%\GameCaptureHook.log`
- Optional manual fallback: `CompositorHook\build\Release\VMTInjector.exe` installs `VMTHook.dll` into a running `vrcompositor.exe` by default; it also accepts `--dll <dll>` and `--process <name|pid>` for any hook/process (for example `VMTInjector.exe --dll GameCaptureHook.dll --process acs.exe`).

## Developer checks

Both work without a headset:

```bat
run.bat --selftest
run.bat --synthetic .test-output\images
```

## Repository layout

- `src/` — C# / .NET 8 WinForms application (`VRMirrorTools`), including the Tier 2 GPU depth-warp shader
- `CompositorHook/` — native x64 C++ hooks (`VMTHook.dll` compositor raw eyes, `GameCaptureHook.dll` game color+depth capture) and injector (`VMTInjector.exe`)
- `.github/workflows/` — CI build and self-test

OpenVR bindings and runtime © Valve Corporation. See [Valve’s license](LICENSE-openvr.txt).
