# Changelog

## VR Mirror Tools v0.7.0

VMT puts a spectator view of your VR game in a separate **OUTPUT** window for a second monitor or OBS. This pre-release includes the changes since v0.5.2.

### Downloads

| Download | Who needs it |
|---|---|
| **VMT-Windows.zip** | Everyone. Extract the whole folder and run **Start VMT.bat**. Requires Windows x64 and the .NET 8 Desktop Runtime. |
| **VMT-AC-ContentManager.zip** | Assetto Corsa with CSP. Drag into Content Manager and enable **VMT_Camera** in Python Apps. |
| **VMT-Unreal-Probe-experimental.zip** | Compatible offline Unreal games with UE4SS. Merge the Mods folder, enable VMTProbe and restart the game. UE4SS is separate. |

[Installation and upgrade instructions](https://github.com/NMabel/VR-Center-Capture/blob/v0.7.0/INSTALL.md) · [Full changelog](https://github.com/NMabel/VR-Center-Capture/blob/v0.7.0/CHANGELOG.md) · [Changes since v0.5.2](https://github.com/NMabel/VR-Center-Capture/compare/v0.5.2...v0.7.0)

### What's new

- **Redesigned controls.** Switch sources and connect from any tab. Live, Still, Waiting and Paused states make it easier to see what OUTPUT is showing. Settings follow the selected source.
- **Experimental Unreal spectator camera.** Connect to a running probe, share a D3D11 texture and adjust FOV, frame cap and resolution live. Includes optional local HUD widgets and a desktop mirror fallback.
- **OpenXR quality and diagnostics.** Compare inverse and experimental forward reconstruction, inspect stereo coverage and replay saved samples in the offline lab.
- **Headset performance.** Added capture limits, frame skipping, GPU budget checks, automatic pauses for OpenXR and on-demand capture for supported integrations.

### Before updating

Close VMT and affected games. Use a fresh desktop folder and update Steam launch options to its new path. The v0.6.9 Unreal probe remains compatible. Update both probe files if using an older version. Existing v0.5.2 Assetto Corsa apps can stay installed.

### Limitations

Only use hooks or mods where permitted. Avoid protected or anti-cheat games. Auto can attach native hooks. Compositor capture can include private overlays. OpenXR reconstruction needs compatible D3D11 stereo depth for geometric centering. HUD placement and edge artifacts vary. The Unreal camera renders an extra view and can reduce headset performance. Start at 30 fps and lower capture scale or stop capture if you notice stutter.

The release build passed desktop self-tests and isolated OpenXR and D3D11 checks. Live performance varies by game and hardware.

## Development history

## VR Mirror Tools v0.6.9 · development build

- Moved FOV controls to Output. Unreal now supports live horizontal FOV changes from 50° to 140° without reconnecting or replacing the render target.
- Unreal defaults to 90° and stores its angle separately from eye profiles and the Assetto Corsa override. Update the Lua probe and restart the game once.

## VR Mirror Tools v0.6.8 · development build

- Unreal capture scale follows OUTPUT at 100% and supports live resizing without reconnecting, including ultrawide windows.
- Statistics display OUTPUT and camera resolutions with the effective scale. Update the Lua probe and bridge together.

## VR Mirror Tools v0.6.7 · development build

- Connect to Unreal Game discovers a compatible running probe and starts the camera on demand. No window picker or hotkey required.
- The Output tab controls FPS and Unreal resolution. Defaults are 30 fps and 100% scale. Reconnect for scale changes up to 200%.
- Update both the Lua probe and the adjacent native DLL, then restart the game once.

## VR Mirror Tools v0.6.6 · development build

- Added an optional Unreal D3D11 bridge and a reusable shared-texture reader. Direct mode bypasses the desktop mirror and skips busy surfaces.
- Schedule 30 fps requests against a clock with one pending game-thread task. Kept the mirror and snapshot paths available.

## VR Mirror Tools v0.6.5 · development build

- Added a live Unreal third camera with optional local HUD widgets. Start the selected game window and press Ctrl+Shift+F11 to activate.
- Reuse one render target and send the game spectator mirror to OUTPUT using Windows Graphics Capture. No per-frame PNG exports.
- Default to 5 fps with an optional 30 fps cap. Stop on expired desktop heartbeat or invalid scene. Live capture temporarily replaces the desktop mirror.

## VR Mirror Tools v0.6.4 · development build

- Added a dedicated Unreal snapshot source and Start Unreal Output launcher. The source holds the latest still without continuously capturing the game.
- Added an offline Ctrl+Shift+F10 shot for owner-only HUD widgets. Ctrl+Shift+F8 remains unchanged. Tested in flight with all five changed flags restored.
- Tested cross-process D3D11 texture sharing with a standalone publisher. The in-game Lua probe still requires synchronous PNG export.

## VR Mirror Tools v0.6.3 · development build

- The native Unreal probe now uses display gamma 2.2 on the capture target by default. This recovered cockpit detail in a paused Unreal 4.27 flight.
- Added optional player camera scalar overrides, exposure bias and five capture-only effect controls. Open Diagnostics or use the standalone settings launcher.
- The probe stays manual. PNG export still stalls rendering. Reducing effects did not demonstrate a speedup in this test.
- Some HUD symbols and mission text remain absent from the native camera. The SteamVR mirror captured both in the comparison. Existing SteamVR, OpenXR and Assetto Corsa capture paths are unchanged.

## VR Mirror Tools v0.6.2 · development build

- The experimental Unreal probe takes its full pose from the evaluated player camera. It explicitly sets and verifies the capture component rotation before rendering. A mismatch stops the shot.
- Ctrl+Shift+F7 logs player and available XR poses without rendering. The cached tracking-to-world result is diagnostic only. It can disagree with the camera on a fast-moving vehicle.
- Verified native 640 × 360 cockpit snapshots in a VR flight on Unreal 4.27, including a stationary head turn and a banked flight. Exposure remains too dark in this test. Synchronous PNG export can stall the game and remains manual.
- SteamVR, OpenXR and Assetto Corsa capture paths are unchanged.

## VR Mirror Tools v0.6.1 · development build

- Added a 15° comparison shot, camera transform logging and explicit render-target release to the optional Unreal probe. Failed cleanup disables further captures.
- Added a standalone Windows frame checker with image preview and blank-frame detection. It starts no capture session.
- Verified separate native renders in a controlled non-VR Unreal 4.27 scene. Live cockpit capture and headset alignment are still unverified. No changes to the SteamVR, OpenXR or Assetto Corsa capture paths.

## VR Mirror Tools v0.6.0 · development build

- Added optional forward reprojection to OpenXR centered view. Inverse Performance remains the default.
- Added optional HUD disparity detection with manual override. Text and transparent surfaces can still move with the underlying scene.
- Added forward color, coverage, depth, HUD diagnostics and GPU timing comparisons to offline replay. Existing v0.5.6 samples remain usable.
- The OpenXR channel stays at version 5. SteamVR and Assetto Corsa retain their existing capture paths. The Unreal probe remains an experimental single-frame test.

## VR Mirror Tools v0.5.6 · development build

- Added one-frame stereo sample recording in Diagnostics and standalone D3D11 replay with the same renderer used for OUTPUT.
- Added ordered composition metadata, confidence, eye contribution, depth-edge diagnostics, three quality renders and machine-readable coverage and GPU timing reports.
- The local OpenXR frame channel is now version 5. Restart both the game and desktop and update Steam launch options to the new folder.
- The optional Unreal one-shot probe is a separate experiment. It has no live VMT connection.

## VR Mirror Tools v0.5.5 · development build

- Added Performance, Balanced and Quality presets to the OpenXR centered camera. Economy and preferred eye are available on Camera even during active depth capture.
- Added optional cached runtime visibility masks, stereo foreground selection and bounded horizontal and vertical gap repair.
- Added experimental HUD protection under Advanced for overlays baked into the preferred eye. This changes the surrounding image inside the selected region.
- Kept capture limits and headset protection independent of the quality preset. Restart the game and desktop with the same build to load the updated layer.

## VR Mirror Tools v0.5.4 · development build

- OpenXR capture defaults to 30 FPS and 50% scale per dimension. The producer checks demand, frame timing, GPU availability and texture budget before scheduling copies.
- Single-eye capture skips unused depth and crops source copies where supported. Economy reconstruction and duplicate-frame skipping reduce desktop work.
- Reversed eye poses, unstable layouts and stale stereo pairs are rejected. Depth and fallback use the same preferred eye for overlapping pixels.
- Added automatic pauses, GPU budget estimates, capture and unique frame rates, CPU timings and presentation timing.
- Added expiring demand for legacy SteamVR hooks and pause-on-minimize for the Assetto Corsa camera. New camera profiles default to 30 FPS.
- Steam provider flags are optional across compatible applications. No per-title preset is required.

Restart both applications and update Steam launch paths. Version 4 of the OpenXR channel requires matching binaries. Live headset stability remains unverified. Stop capture if stutter or unexpected motion occurs.

## VR Mirror Tools v0.5.3

- Added OpenXR capture stages, per-eye attachment validation, result codes, launch correlation and redacted launch arguments to diagnostics and reports.
- Added raw eye colors, device depth, linear depth and stereo coverage previews. The per-eye diagnostic views can display a single eye independently of the stereo gate.
- Added optional reversed-Z recovery for fresh, unambiguous detached double-wide depth. Require depth keeps the strict submitted-depth path.
- Added an optional Steam provider override and corrected conflicting headset flags, including the malformed SteamVR-vr argument.
- Expanded the D3D11 test matrix to cover double-wide BGRA sRGB and D32/S8 layout, D16, D24/S8 MSAA, D32, unequal resolutions, infinite far, missing and invalid attachments and stale depth.

Restart the desktop and game together. The Assetto Corsa apps are unchanged.

## VR Mirror Tools v0.5.2

- Added a Steam App ID launcher and a per-game launch option that passes OpenXR layer settings to the game.
- Added Require depth, Force fallback, a logarithmic depth map and a 10 cm wireframe grid for comparing centered reconstruction with the fallback.
- Added OpenXR diagnostics and text reports with runtime, per-eye formats, depth direction, IPD and performance metrics.
- Added GPU tests for one missing eye, both missing depth images, automatic recovery and diagnostic previews.

Restart games launched with v0.5.1 to load the updated shared texture metadata protocol. Assetto Corsa apps are unchanged. Steam and headset testing is still needed.

## VR Mirror Tools v0.5.1

- Added **OpenXR centered view** with per-eye pose, asymmetric field of view and depth reconstruction. The spectator camera sits halfway between the submitted eyes.
- Added a labeled single-eye approximation when either depth image is missing. Depth resumes automatically when available.
- Kept the existing SteamVR shader path separate. Both OpenXR sources pause the Assetto Corsa camera.
- Added a cross-process D3D11 test for image slices, depth conversion, fallback, reconnection and output pixels.

## VR Mirror Tools v0.5.0

- Added **OpenXR headset view**, an opt-in x64 OpenXR API layer and D3D11 texture sharing. Launch a game from Controls or Start OpenXR.bat.
- Added capture heartbeat and GPU adapter matching. Auto, raw VR, compositor, window and CSP remain separate choices.

The v0.5.1 Windows package includes both milestones. Existing v0.4.0 Assetto Corsa installations can keep their Lua and Python apps.

## VR Mirror Tools v0.4.0

This prerelease updates the Windows controls and Assetto Corsa camera telemetry. **Update both ZIPs** to see camera FPS alongside output FPS.

## Changes since v0.3.0-beta.1

- **Camera** now shows the controls for the active renderer. Choose Centered, Left eye or Right eye for VR. Stitch and Blend remain available under Advanced.
- **Profiles** remember camera settings per source. Choose Gameplay, Streaming or Cinematic, or save and load a JSON profile. Imports leave capture permissions and desktop output settings unchanged.
- **Stabilization** offers Off, Light, Balanced, Cinematic and Custom. Optional adaptive cropping reduces black edges in single-eye views.
- **Output** adds aspect ratio locking and separate resets for framing, motion, output and masking.
- **Diagnostics** adds an optional overlay with output FPS, AC spectator FPS and GPU time for VMT drawing. The overlay appears in recordings when enabled. GPU time excludes the game's rendering work.
- **Auto** skips unnecessary OpenVR mirror acquisition when a higher-priority camera supplies frames.
- **Assetto Corsa** keeps independent render resolution, FOV, frame cap and original scene lighting controls. The camera still shuts down when VMT closes or switches to another source.

## Install or upgrade

1. Close VMT and Assetto Corsa. Extract **VMT-Windows.zip** to a writable folder. Install the [.NET 8 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/8.0). To retain preferences in a new folder, copy your previous settings.json before launch.
2. For Assetto Corsa, drag **VMT-AC-ContentManager.zip** into Content Manager. Verify both the Lua and Python apps are included. If needed, extract the archive directly into the game folder.
3. Enable **VMT_Camera** under Settings → Assetto Corsa → Python Apps. Run **Start VMT.bat** and select **Assetto Corsa (CSP center camera)**. See the [AC setup and cockpit sunlight guide](https://github.com/NMabel/VR-Center-Capture/blob/v0.4.0/csp/VRMirrorCenterShot/README.md).

Auto can attach a native game hook. Check game and anti-cheat rules before using hooks. The OpenVR compositor can show private overlays.

## Known limitations

The synthetic renderer suite still reports failures in two single-eye CPU depth tests, `depth_center_leftonly` and `depth_center_rightonly`. The previous beta produced identical results. Live headset performance and in-game camera switching still need testing.

[Compare changes with the previous beta](https://github.com/NMabel/VR-Center-Capture/compare/v0.3.0-beta.1...v0.4.0)
