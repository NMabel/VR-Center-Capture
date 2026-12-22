# VR Mirror Tools v0.5.2

- Added a Steam App ID launcher and a per-game launch option that passes OpenXR layer settings to the game.
- Added Require depth, Force fallback, a logarithmic depth map and a 10 cm wireframe grid for comparing centered reconstruction with the fallback.
- Added OpenXR diagnostics and text reports with runtime, per-eye formats, depth direction, IPD and performance metrics.
- Added GPU tests for one missing eye, both missing depth images, automatic recovery and diagnostic previews.

Restart games launched with v0.5.1 to load the updated shared texture metadata protocol. Assetto Corsa apps are unchanged. Steam and headset testing is still needed.

# VR Mirror Tools v0.5.1

- Added **OpenXR centered view** with per-eye pose, asymmetric field of view and depth reconstruction. The spectator camera sits halfway between the submitted eyes.
- Added a labeled single-eye approximation when either depth image is missing. Depth resumes automatically when available.
- Kept the existing SteamVR shader path separate. Both OpenXR sources pause the Assetto Corsa camera.
- Added a cross-process D3D11 test for image slices, depth conversion, fallback, reconnection and output pixels.

# VR Mirror Tools v0.5.0

- Added **OpenXR headset view**, an opt-in x64 OpenXR API layer and D3D11 texture sharing. Launch a game from Controls or Start OpenXR.bat.
- Added capture heartbeat and GPU adapter matching. Auto, raw VR, compositor, window and CSP remain separate choices.

The v0.5.1 Windows package includes both milestones. Existing v0.4.0 Assetto Corsa installations can keep their Lua and Python apps.

# VR Mirror Tools v0.4.0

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
