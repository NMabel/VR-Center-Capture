# Unreal spectator camera · VMT 0.7.0

This is a separate experimental UE4SS Lua mod for offline, moddable Unreal games. It uses Unreal's native SceneCapture2D component. No Unreal Editor or engine rebuild is required. Only live capture needs VMT running.

## Install and remove

1. Close the game. Use only a compatible, permitted UE4SS installation with UEHelpers. The runtime tested here was [UE4SS 4.0.0](https://github.com/UE4SS-RE/RE-UE4SS/releases/tag/v4.0.0) on Unreal 4.27. Follow the game's modding guidance. Avoid protected or multiplayer titles. The loader is separate and can affect stability or performance even with no camera running.
2. Extract the probe ZIP so that `Mods/VMTProbe/Scripts/main.lua` is under the existing UE4SS folder with VmtUnrealBridge.dll beside main.lua. Preserve all other mods and settings. Add `VMTProbe : 1` to the existing `Mods/mods.txt` above any built-in keybinds. Confirm the camera-ready message in UE4SS.log.
3. To remove, exit the game, remove that line and the VMTProbe folder. Disable any dedicated test loader separately if no longer needed.

## Live OUTPUT

1. Restart the game once after installing the updated probe and DLL. Check UE4SS.log for “Connect listener ready”. The listener waits on a process-specific event. It does not render when idle.
2. Launch **Start Unreal Output.bat** and click **Connect to Unreal Game**. Keep one supported game and one VMT open and unminimized. The game and VMT must use the same Windows temp directory. No hotkey is needed. VMT refuses to guess between multiple detected games.
3. **Direct GPU sharing** uses an optional native x64 D3D11 module. VMT opens a dynamically sized keyed shared texture on the same adapter. The selected window identifies the game process. Direct mode leaves the desktop mirror unchanged. The DLL observes D3D11 render-target creation and binding, and remains loaded until game exit. Only use in permitted offline games. Stop if OUTPUT is incorrect or the headset stutters. If unsupported, disable Direct GPU sharing before Start to use the mirror path. [Unreal Spectator Screen](https://dev.epicgames.com/documentation/en-us/unreal-engine/virtual-reality-spectator-screen?application_version=4.27) displays it in place of the desktop mirror. VMT copies that window on the GPU. Window scaling, letterboxing and overlays can affect the result. Verify the picture before recording OUTPUT with OBS. Camera fps estimates scene submissions over at least 1.5 seconds. Output fps counts desktop draws, which can repeat a frame.
4. **Disconnect**, switch source, minimize OUTPUT, close VMT or press Ctrl+Shift+F11 to end live capture. The probe checks for a changing heartbeat and stops after roughly a second of inactivity while game callbacks run. In mirror mode it requests the previous mode if available, otherwise single-eye mode 2. Avoid games with custom spectator textures. Restart the game if the mirror does not return.
5. Under **Output → Unreal capture**, the shared capture FPS cap defaults to 30 and applies live, limited by the output cap. Unreal scale is independent of OpenXR scale. Reconnect to change HUD or sharing. Scale changes and OUTPUT resizing apply live after a 300 ms pause in adjustments. At 100% the render target matches the window client area. At 50% each dimension is halved. Large requests are proportionally limited to 16,777,216 pixels and 8192 per side. Show live statistics over OUTPUT displays output size, actual camera dimensions and width percentage. Doubling both dimensions quadruples pixel count. Stop at any sign of stutter. No automatic GPU headroom detection. The offline HUD option temporarily changes owner visibility for each capture as described below. Restart capture if the game recreates its HUD. Stop before map changes.

## Snapshots

Launch **Start Unreal Output.bat** or choose **Unreal · third camera** from the source list. OUTPUT shows the last completed shot, including one from a previous session if present. Check the filename in the status line. The desktop reads the filename from %TEMP%/VMT-Unreal-last.txt and holds the image until the next shot. This is the idle view when live capture is off. The PNG path requires the game and VMT to use the same Windows temp directory.

**Ctrl+Shift+F8** takes the standard shot. **Ctrl+Shift+F10** is an optional offline HUD test. It temporarily clears Only Owner See on visible widget components belonging to the local pawn, captures once, and restores the flags before export. A simultaneous view could see these elements. Use only in an offline game that permits mods. Inspect the [VMT] restoration count in UE4SS.log. If restoration fails, exit and restart the game. Widgets drawn by other systems can remain missing.

The desktop can also receive a D3D11 snapshot from a compatible native publisher. The Lua probe does not provide the native texture handle and uses PNGs only for snapshots.

## Live framing

Adjust **Output → Horizontal FOV** during capture. The range is 50° to 140° with a 90° default. The status line reports the angle read back from the capture component. Narrow angles may crop game widgets. This setting is independent of the headset, eye profiles and 90° stills. Restart the game once after updating the Lua script.

## Camera visuals

Open **Camera → Camera visuals** in VMT or run **Unreal Camera Settings.bat** independently. Save to apply changes on the next shot. The probe reads %LOCALAPPDATA%/VRMirrorTools/UnrealCamera.ini once per request. Use Defaults and Save to restore the original options. Reload the game after upgrading the Lua script.

- **Display gamma 2.2** sets the LDR render target before capture. This preserved shadow detail that the engine-default target lost during the Unreal 4.27 test. Clear it for comparison or if your game already compensates.
- **Use supported player camera overrides** requests numeric exposure, film, white balance and effect overrides from the player camera cache when available. Normal scene lighting and shadows stay enabled. This does not copy post-process materials, exposure history, temporal antialiasing history, headset distortion or UI passes.
- **Exposure bias** at zero leaves the scene alone. Nonzero values adjust the copied camera bias where available, or set an explicit capture bias otherwise. The result depends on the game’s exposure method.
- Checked effects retain their scene settings. Clear a box to request zero intensity for supported properties on the temporary capture component. Unreal versions differ. The log reports how many overrides were applied. Reductions can affect lighting and do not guarantee faster rendering. The test showed no export-time benefit.
- Use the optional HUD shot for owner-only widgets. Some games draw instruments in the scene but draw other symbology only in the player view. Use the headset mirror when that UI is essential. The probe does not modify the player camera, global quality settings or headset.

## Pose checks and capture

- **Ctrl+Shift+F7** logs the evaluated player camera and, where available, headset tracking coordinates and the tracking-to-world transform result. It creates no render target. Compare two head positions while stationary. If the player camera does not follow the headset in a particular game, this method cannot guarantee a head-tracked result.
- The probe uses the game’s evaluated camera for position and rotation. Applying an extra HMD transform could double the movement. A cached tracking-to-world transform can also lag a moving vehicle. The probe verifies the actual capture component after setting rotation and aborts on a position or orientation mismatch.
- Start in a lit, stationary 3D scene without VR. For a VR check, set the headset down and turn it by hand. Pause if possible. Synchronous exports can stall rendering for well over 100 ms.

- **Ctrl+Shift+F8** takes one 640 × 360, 90° shot from the player camera manager. **Ctrl+Shift+F9** takes a separate shot turned 15° to the right. Wait at least five seconds between shots. Fixed objects should move left. The player's orientation should not change.
- Look in `%TEMP%` for `VMT-Probe-<time>-view.png` and `-yaw.png`. Run **Check Unreal Frame.bat** from the Windows package to select a PNG or drop one on the batch file. For automation run `dotnet VRMirrorTools.dll --unreal-check "path/to/file.png"`. Exit code 1 means unreadable, unexpected format, blank or low detail. A dark or simple valid scene can fail this heuristic. A pass only proves visible variation, so inspect the image and compare the two views.
- UE4SS.log contains [VMT] entries for the world, requested pose, component pose and export. Do not rely on a valid PNG header alone. A startup menu can be all UI over an empty world. Stop on cleanup errors, unstable behavior or an unexpected camera. Failed cleanup blocks further captures until restart.
- The capture actor has no target until automatic updates are disabled. For snapshots the probe captures once, exports synchronously, destroys the actor and releases the render target. There is no frame loop. Rendering and readback can hitch. Do not use this for recording or while wearing a headset.
- The player camera can omit the late HMD pose. This is a game-thread snapshot. It does not reproduce compositor late updates or guarantee HUD, exposure or post-processing parity. Other games and engine builds require separate testing.

## API references

- [UE4SS game thread](https://docs.ue4ss.com/dev/lua-api/global-functions/executeingamethread.html), [world spawning](https://docs.ue4ss.com/dev/lua-api/classes/uworld.html) and [runtime enum lookup](https://docs.ue4ss.com/dev/lua-api/classes/uenum.html)
- [Epic CaptureScene](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Engine/Components/USceneCaptureComponent2D/CaptureScene?application_version=5.5) and [render targets](https://dev.epicgames.com/documentation/en-us/unreal-engine/API/Runtime/Engine/UKismetRenderingLibrary)
