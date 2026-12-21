# VMT Center Camera (CSP)

## Install

With AC closed, drag **VMT-AC-ContentManager.zip** into Content Manager.
Check the install queue for both apps. If either is missing, extract the
archive into the Assetto Corsa game folder, merging the apps directory.
Manual installation from source uses these relative paths:

- `csp/VRMirrorCenterShot` → `apps/lua/VRMirrorCenterShot`
- `csp/python/VMT_Camera` → `apps/python/VMT_Camera`

In Settings → Assetto Corsa → Python Apps, check **Enable Python apps**
and **VMT_Camera**. Start a session and open **VMT Center Camera** in the
sidebar if needed. The Python companion signals the Lua loader via session
storage. Uncheck just VMT_Camera before starting AC to keep the camera
module unloaded. The small Lua loader still checks the flag once a second.
To disable even the loader, use the CSP activation script below.

Extract **VMT-Windows.zip** separately into a writable folder. Install the
.NET 8 Desktop Runtime for Windows x64. Run **Start VMT.bat** and select
**Assetto Corsa (CSP center camera)**. Auto also enables the camera and can
attempt game hook attachment when no CSP feed is available. Use the AC
source for CSP-only capture. Neither ZIP changes your Smart Shadows profile.

**Render size** changes the third camera only. The desktop output and VR
eyes keep their own sizes. Try 960×540 or 640×360 with output fixed at 1080p.
Compare GPU frame time from the same parked position, keeping weather, FOV,
FPS caps and lighting fixed. Pixel percentages do not predict total GPU cost.
If allocation fails, the previous camera stays active. Select a different
size to retry.

## Remote camera controls

The v0.4.0 camera reports its measured FPS in hundredths in the shot header reserved2 field. Older modules still render but omit the camera FPS readout. VMT GPU time covers the desktop renderer only.

Keep the app active. VR Mirror Tools takes over the spectator enable switch,
FOV, frame cap and original lighting while connected. Assetto Corsa and Auto
request a camera. Raw eyes, compositor and window capture release it.
The camera starts off, regardless of any older saved Lua preference. It waits
for the VMT heartbeat to change before allocating a render target. Closing VMT
clears the command and the next Lua update releases the camera. If VMT crashes
or stalls, Lua stops the camera after 1.5 seconds without a heartbeat. The
in-game panel shows why the camera is idle. Leave the app enabled for automatic
reconnection. VMT builds predating remote camera controls cannot start it.

VMT writes one aligned uint32 to `Local\VMT_CSPControl_v1`. Bits 0–6 hold FOV
(0 follows AC), 7–13 hold the FPS cap (0 uncapped), 14 enables rendering,
15 selects original lighting, 16–20 carry a heartbeat, 21–23 select render size and 24–31 hold 0x56.
Lua echoes the low 16 bits in the shot header's reserved3 field and clears
the shared texture handle when it stops. The separate
read-only control mapping remains available while rendering is paused.

To deactivate the entire Lua app before launching AC, exit AC and run
`.\tools\Set-CspCenterShotEnabled.ps1 -Action Disable` from the project folder.
Use `-Action Enable` to restore its activation. The script backs up CSP's app
state and refuses to change it while AC is running. This is a separate
pre-launch control, not a checkbox in Content Manager's Python apps list.

This experimental path publishes the CSP shared render texture and frame
metadata to the VMT spectator window. Scene coverage, camera pose and image
parity with the normal game view still require validation.

## Independent output controls

The app can set the GeometryShot's output width and height (apply recreates the
texture), cap only the GeometryShot update rate, and override its projection
FOV. These settings do not change AC's window resolution, headset eye
resolution, headset refresh rate, or the game's camera FOV. Resolution and
shared handle changes are local to the test app; a future VMT consumer must
reopen the texture when the handle changes.

The live diagnostics report the CSP/AC runtime flags available through the Lua
API (post-processing, HDR, linear color space, VR connection, exposure, and
MSAA). Single Pass Stereo and VRS are not exposed as runtime fields by this
API, so their active config must be checked separately. GeometryShot's YEBIS
mode applies the main PP filtering/HDR-to-LDR settings, but its lighting and
exposure still need explicit parity controls.

The preview has a gamma slider, a positive white-point control, and an optional
CSP LCS-aware conversion test. CSP's UI API disables the tonemapping stage when
the white point is zero; the earlier preview test passed zero, so its gamma
slider could not have an effect. These controls wrap only the displayed
GeometryShot image; they do not alter the shared texture, game color settings,
or headset eye render.

The app publishes its shared GeometryShot and current preview gamma/white point
through `Local\VMT_CSPShot_v2`.
`VRMirrorTools` in **Auto** reads that handle read-only and prefers the mono shot over the
stereo eye-capture path while CSP is publishing fresh frames; if the CSP app
stops or the shared shot becomes stale, the existing eye-capture path is used.
**Assetto Corsa (CSP center camera)** waits for fresh frames with a black output.
**VR view (raw eyes)** and **OpenVR compositor (with overlays)** ignore the shot.
The compositor presents the shot without the preview gamma/white-point
transform. The earlier experimental approximation was removed because it was
not validated against CSP's tonemapping. Neither path writes back to the CSP
texture or HMD eye targets.

The shot requests a floating-point scene texture so that linear-color-space
values below 1/255 survive until Weather FX and YEBIS. In the tested CSP
version, YEBIS resolves the shared output to RGBA8; CSP's SDK warns that
antialiasing expects its default format, so compatibility and appearance must
be checked on other CSP versions and weather styles.
The app also emits a throttled `[VMT_DIAG]` line to CSP's log once per second
with live color-space, exposure, weather, render-rate, resolution, FOV, and
preview-correction state. `tools/Collect-ACVRDiagnostics.ps1` captures those
lines alongside AC/CSP config and process information. Pass
`-LaunchIfNeeded` to have it invoke Content Manager's current **Go!** action if
AC is not already running; it refuses to launch if the configured car or track
is missing.

## Known proof-of-concept limitations

- `ac.getSim().cameraPosition` may not be the exact tracked HMD midpoint on
  every VR runtime. The app will compare it with the existing OpenVR pose.
- CSP's geometry shot is a second scene render and costs GPU time.
- CSP scene shots do not necessarily reproduce the game's complete post-process
  chain or all screen-space UI. CSP supports optional scene features such as
  transparent passes, particles, sky, grass, and original lighting.
- Original scene lighting is enabled by default. Exposure override is disabled
  by default, so GeometryShot uses CSP's documented scene exposure. Both
  controls remain available for comparison.
- The spectator renders once per requested update in `render.onSceneReady`,
  after CSP updates shadows and reflections. It requests Main shaders and
  dedicated shadows. If setup rejects dedicated shadows at startup, the app
  logs the error and uses CSP's default shadow set.
- To check cockpit lighting, park in direct sun with a shadow across the wheel.
  Compare the shadow edge and glove highlights with the headset while turning
  the wheel. Keep exposure fixed. Try **default shadows** if dedicated shadows
  hurt VR frame time. Verify lighting for each car and weather preset.
- **Confirmed cockpit sunlight fix (Honda S2000, ddm_honda_s2000_ap1).**
  With Smart Shadows' two fallback settings disabled together, the spectator
  view regained direct sunlight and moving shadow edges on the driver's gloves
  and steering wheel. Changing shadow sets alone did not resolve it. The test
  did not isolate which individual switch was necessary. For missing sunlight
  only inside the cockpit, check `[VMT_SHADOWS]` in
  `Documents/Assetto Corsa/logs/custom_shaders_patch.log`. A value of -1 means
  the key was unavailable. To test without CSP's fully shaded interior fallback,
  set both keys below in `Documents/Assetto Corsa/cfg/extension/smart_shadows.ini`
  while AC is closed, then restart. These settings affect the whole profile,
  including mirrors. Restore the previous values or remove newly added keys
  to revert. A 0/0 readout confirms configuration only. Check that sunlight
  moves across the gloves and that the roof still blocks it.

  ```ini
  [WITHOUT_SHADOWS]
  SHADOWED_INTERIOR_MAIN=0
  SHADOWED_INTERIOR_MIRROR=0
  ```
- The exposure scale can be reduced to 0.01× to test whether YEBIS can bring
  original lighting back into range without clipping the cockpit.
- The app does not call global color-correction APIs, since those could change
  the game's headset render as well as the spectator shot.
