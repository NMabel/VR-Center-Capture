# VR Mirror Tools (VMT)

A Windows capture tool for OpenXR, SteamVR, Assetto Corsa and desktop windows for streaming, recording and desktop viewing. It opens a clean **OUTPUT** window and a separate **Controls** window. The mirror works on its own. OBS or another recorder is optional.

## Run

On Windows 10 2004 or newer (x64), install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) and [Visual Studio 2022 C++ build tools with CMake](https://visualstudio.microsoft.com/downloads/) (needed once to compile the native hook), clone the repository and double-click `run.bat`. The first build needs internet access for NuGet packages, [Valve’s OpenVR DLL](https://github.com/ValveSoftware/openvr/tree/v2.15.6) (verified by SHA-256) and MinHook (fetched by CMake).

`run.bat` builds `CompositorHook\build\Release\VMTHook.dll` automatically if it is missing, then bundles it next to the app.

VR Mirror Tools is launched manually by you: it does not register a Windows/SteamVR startup entry and does not start itself alongside SteamVR.

## Choose a source

In **Controls → Capture → Source**, choose a feed. The choice is saved immediately.

| Source | Output |
| --- | --- |
| OpenXR headset view (D3D11) | Shows the selected eye from an OpenXR game launched through VMT. |
| OpenXR centered view (D3D11) | Reconstructs a midpoint view when both submitted views have depth. Otherwise uses a single eye aligned at the focus distance. |
| Auto | Prefers the CSP camera, then game capture, then the VR mirror. |
| Assetto Corsa (CSP center camera) | Looks for a driving session and connects to the VRMirrorCenterShot shared texture. Stays black while waiting and reconnects after restart. No game DLL injection required. |
| VR view (raw eyes) | Uses the SteamVR raw eye hook before overlays, even while CSP is publishing. |
| OpenVR compositor (with overlays) | Uses the OpenVR mirror directly. Dashboards and notifications can appear on stream. |
| Game / app window | Captures a window you select. |

The third camera stays off when VMT is closed. Leave the Lua app active so it can receive commands. **Assetto Corsa** and **Auto** request the camera while VMT is running, even when no recording is in progress. **VR view**, **OpenVR compositor**, and window capture release it. If VMT crashes, the camera shuts down after 1.5 seconds without a heartbeat.

Enable **VMT_Camera** in Content Manager → Settings → Assetto Corsa → Python Apps before starting AC. Under **Assetto Corsa · spectator camera**, select **Render size** independently of the desktop window (640×360 through 2560×1440, default 1280×720), override game FOV (40–120 degrees), limit third-camera FPS (0 means uncapped), or toggle original scene lighting. The output FPS cap only limits the desktop window. Look for **Camera settings applied** to confirm the Lua app acknowledged the controls. In Auto, the panel appears when CSP supplies frames. **Advanced** reveals additional controls for the current source.

See [CSP installation and the confirmed cockpit sunlight fix](csp/VRMirrorCenterShot/README.md).

### Tier 2: game eye color + real scene depth (`GameCaptureHook.dll`)

The generic D3D11 game hook (`GameCaptureHook.dll`) injects into a running game process, copies the game's final per-eye color textures plus its real scene depth into shared textures, and publishes their handles through `Local\VMT_GameCapture`. VR Mirror Tools picks them up automatically and runs a GPU depth-aware reprojection into a single centred mono camera at the midpoint of the eyes. It reprojects the primary (right) eye into a single centred mono camera and uses the other eye to fill pixels the primary eye cannot see, so spectators get a centred GoPro-style view with no stereo separation or parallax instead of one focus plane. Keeping one primary eye avoids mixing two slightly offset copies of head-locked HUD/UI overlays.

1. Start the VR game (Assetto Corsa, VRChat, or any D3D11 VR title) and enter VR.
2. Inject the hook into the game process: `run.bat --inject-game acs.exe` (or a PID), or `CompositorHook\build\Release\VMTInjector.exe --dll CompositorHook\build\Release\GameCaptureHook.dll --process acs.exe`.
3. Keep **Source** on **Auto**. When the app sees the shared capture it switches to it (the status line shows `Game capture: PID … WxH stereo depth`).

No hook is required to launch the game; inject after the game is running. Injecting into games is done at your own risk (some titles, including VRChat and Assetto Corsa with CSP, may restrict third-party injection or anti-cheat). The hook recovers near/far and reversed-Z from the game's projection matrix as it streams constant buffers; if distant geometry parallax looks off you can override them in **Advanced** in the Controls window, with `--near` / `--far`, or with `GameNearZ` / `GameFarZ` in `settings.json` (0 = auto). The VR camera **View** / **Source eye** / **Center offset** controls do not apply in Tier 2 because the output camera is always the centred mono midpoint; use the **Camera position and aim** to offset or aim it. If no game capture is present the app falls back to the normal OpenVR mirror. Hook log: `%TEMP%\GameCaptureHook.log`.

### Clean path: real game camera window

For a true centred view with no reprojection or reconstruction artifacts, capture the game's own camera output as a window:

1. In the game, open its camera / stream / spectator output as a separate window (for example VRChat's camera window).
2. In VR Mirror Tools, set **Source** to **Game / app window (real render)**.
3. Open the window list, pick the game's camera window, and click **Start**.

This copies the real rendered frames with **Windows Graphics Capture**, so it needs no OpenVR runtime, tracking or eye data. **Zoom** and **X/Y** frame the captured image. The virtual culling mask also applies.

- **OpenVR compositor** requires a running OpenVR runtime with D3D11 mirror support, such as SteamVR. In **Auto**, **Use raw eyes for VR fallback** is enabled by default: VR Mirror Tools automatically attaches `VMTHook.dll` to SteamVR's `vrcompositor.exe` and reads the raw pre-overlay left/right eye textures. No separate injector step is needed, and SteamVR restarts are handled automatically. If you turn the filter off, the standard compositor mirror is used and SteamVR dashboards/overlays may appear in the output.
- **Game / app window (real render)** works independently of OpenVR using **Windows Graphics Capture**. Choose a window, then click **Start**. Zoom and X/Y adjust the existing image. This source has no VR tracking or eye data, but gives a true real render when you capture a game camera window.

Window mode starts black each session. Opening the list stops capture. Keep the captured window visible and unminimized. If the target closes, is minimized, blocks capture or stops supplying frames, the output goes black on detection. A stalled feed can take a few seconds to detect. Switching back to OpenVR requires your confirmation. Some apps silently return black frames or draw their own overlays inside the selected window.

## Test OpenXR with Steam in v0.5.2

1. Extract the entire Windows ZIP to a stable location and run **Start VMT.bat**. Restart any game launched with the previous layer. Select **OpenXR centered view (D3D11)**.
2. Choose **Steam launcher… → Copy launch option**. In Steam, open the game's **Properties → General → Launch Options**. Save any existing options first. Paste VMT's command, keeping game arguments after `%command%`. Avoid combining multiple wrappers.
3. Enter the numeric Steam App ID from the store URL in VMT and click **Launch via Steam**. Steam Play also works once the option is set for that title. Choose the game's native OpenXR and D3D11 modes. A separate launcher that discards its environment can prevent capture.
4. Enable **Require depth** and enter gameplay. **Centered · stereo depth** means VMT received usable depth metadata and textures for both views and selected geometric reconstruction. A missing depth view turns OUTPUT black. A game can still submit a blank or inaccurate texture, so inspect the map.
5. Choose **OUTPUT view → Depth map**. Expect nearby objects to be brighter than the background. The grayscale range is logarithmic from 10 cm to 100 m. Magenta marks pixels without a reconstruction. **Wireframe** projects a 10 cm camera-space grid onto the depth surface. It does not expose the game's mesh. Both previews require stereo depth and will appear in recordings.
6. For comparison, return to **Color**, clear **Require depth**, and check **Force fallback**. Hold a hand in front of a distant object and toggle fallback while keeping your head still. Turn stabilization off for this comparison. Require depth is saved. Test previews and forced fallback reset on source changes or restart.
7. Open **Diagnostics → Save capture report…** to export the current game, PID, runtime, eye dimensions, DXGI formats, sample counts, depth direction, IPD and VMT output metrics. Check the file before sharing. Without a fresh frame, game telemetry is unavailable.

Restore the original Steam launch options to stop using the wrapper. Do this before moving or removing VMT. The wrapper is per game and remains configured even when VMT is closed. No global OpenXR registration is needed.

## OpenXR quick start

1. Extract the complete Windows ZIP and run **Start VMT.bat**. Select **OpenXR centered view (D3D11)** in the source list. Auto keeps its original capture order.
2. Close the game if it is already running. Choose **Launch OpenXR game…** and select its 64-bit executable. For launch arguments, run `"Start OpenXR.bat" "C:\Games\Example\Game.exe" <game arguments>` from the extracted folder. Use the game's OpenXR and D3D11 modes.
3. Check the status in Controls. **Centered · stereo depth** uses both eye poses and depth. **No depth** uses the fallback eye and a single focus plane. **OpenXR headset view** lets you compare either eye. Switch sources without restarting the game.
4. Switch away or exit VMT to stop requesting frames. The layer releases its capture textures when it sees the inactive request or a heartbeat timeout. Launch the game normally next time to omit the layer altogether.

The launcher sets the [OpenXR loader](https://registry.khronos.org/OpenXR/specs/1.1/loader.html) environment for the child process only. It leaves the system runtime and registry alone. Launchers that restart through another process may drop these settings. Use one game and one VMT instance at a time. Only use this with titles that permit API layers.

The layer reads the first supported stereo projection. Separate overlays, protected images, quad views, D3D12, Vulkan and OpenVR-only games are outside this path. Games must submit [composition depth](https://registry.khronos.org/OpenXR/specs/1.1/man/html/XrCompositionLayerDepthInfoKHR.html) for both eyes for geometric reconstruction. Engine choice alone does not determine support. Missing surfaces can leave holes around hands and cockpit edges. Reduce output FOV if borders are visible. Assetto Corsa's CSP camera remains available for a separately rendered scene.

Capturing costs GPU bandwidth and memory. The layer snapshots eligible swapchains before release and packs linear RGB and depth in metres into a shared half-float stereo texture. VMT copies the eyes on the same GPU. Output resolution and FPS affect desktop rendering. They do not change the game's swapchain size or guarantee fewer copies in the game.

## Controls

**Camera** follows the active renderer. Choose Centered, Left eye or Right eye for VR. Centered reprojects one eye toward the midpoint at the focus distance. Objects outside that plane can still shift. The dedicated AC camera uses its own FOV and real scene render. With game depth active, VMT hides the eye alignment controls and keeps FOV, stabilization and rig adjustments.

**Motion** offers Off, Light, Balanced, Cinematic and Custom. Custom exposes rotation, position, responsiveness and lag. Calibrate horizon while looking forward. Horizon lock ranges from natural tilt at 0% to full leveling at 100%. Optional adaptive crop narrows the single-eye view to keep the image within the available eye texture. It can trim up to 30% of the projected span. Extreme angles and nonrectangular lens masks can still expose black areas.

### Camera profiles

| Preset | FOV | VR motion | Horizon lock | AC camera cap |
| --- | --- | --- | --- | --- |
| Gameplay | 105 degrees | Light | 0% | Uncapped |
| Streaming | 90 degrees | Balanced | 65% | 60 FPS |
| Cinematic | 78 degrees | Cinematic | 100% | 30 FPS |

Presets affect only the current rendering method. The AC preset keeps your chosen resolution and lights. Streaming and Cinematic enable adaptive crop where supported. VMT remembers camera settings per selected source. Auto has its own profile. Save and load JSON camera profiles from Camera. Imports keep the selected source, game attachment permissions, overlay preferences and desktop output settings.

**Advanced** contains preferred eye, center offset, focus, frame X/Y in pixels and physical camera translation in millimetres. Positive X, Y and Z point right, up and forward. Aim uses yaw, pitch and roll in degrees. Existing safety limits still apply. Stitch and Blend are experimental and may produce seams or double images. Seam feather appears only for Stitch.

**Output** controls the desktop size, aspect lock, FPS, VSync and mask independently of the AC render target. Size presets set a new aspect ratio. Double-click OUTPUT to toggle borderless mode. F12 captures the displayed image.

**Diagnostics** shows tracking and GPU information, reconnects capture and offers a statistics overlay. The overlay is off at startup and appears in recordings and screenshots when enabled. VMT GPU milliseconds measure the desktop drawing commands using nonblocking Direct3D timestamp queries. They exclude the game and presentation wait. Camera FPS comes from the v0.4.0 Lua module. Output FPS counts desktop frames, which can repeat a camera frame.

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

These checks work without a headset. UI and synthetic rendering need a Windows desktop. The synthetic suite has two known single-eye CPU depth failures (depth_center_leftonly and depth_center_rightonly), also present in v0.3.0-beta.1.

```bat
run.bat --selftest
run.bat --ui-test .test-output\ui
run.bat --synthetic .test-output\images
```

## Repository layout

- `src/` — C# / .NET 8 WinForms application (`VRMirrorTools`), including the Tier 2 GPU depth-warp shader
- `CompositorHook/` — native x64 C++ hooks (`VMTHook.dll` compositor raw eyes, `GameCaptureHook.dll` game color+depth capture) and injector (`VMTInjector.exe`)
- `.github/workflows/` — CI build and self-test

OpenVR bindings and runtime © Valve Corporation. See [Valve’s license](LICENSE-openvr.txt).

OpenXR headers from [Khronos OpenXR-SDK release-1.1.53](https://github.com/KhronosGroup/OpenXR-SDK/tree/release-1.1.53) are bundled with LICENSE-OpenXR.txt.
