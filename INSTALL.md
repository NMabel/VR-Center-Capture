# Install VR Mirror Tools v0.7.0

[Open the release assets](https://github.com/NMabel/VR-Center-Capture/releases/tag/v0.7.0). Download **VMT-Windows.zip** for every setup. The other two ZIPs add native cameras to specific games. The GitHub source archives are for developers.

## Windows app

1. Use 64-bit Windows 10 version 2004 or newer. Install the **Desktop Runtime 8.0.x** for **Windows x64** from [Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/8.0).
2. Extract the entire Windows ZIP into a writable folder you intend to keep. Leave the DLLs and OpenXR folder together. No SDK or compiler is needed for the ZIP.
3. Open **Start VMT.bat**. Select a source at the top of Controls. The button beside it connects, stops or retries that source. **Alt+S** opens the source list. **Alt+1** through **Alt+4** select visible tabs.
4. Check **Live** before recording. **Still** means OUTPUT is showing a saved snapshot. Use **Diagnostics** for details and optional statistics. Statistics appear in recordings.

## Upgrading

Close VMT and games using it. Extract the new desktop ZIP into a fresh folder. Keep the old folder until the new setup works. To retain settings, copy only your old `settings.json` while VMT is closed. This can restore automatic attachment settings. Replace any Steam launch option that points at the old folder. Restart SteamVR if it still has an earlier hook loaded.

The v0.6.9 Unreal probe works with this release. For older versions update both the Lua script and bridge together. Existing Assetto Corsa users can keep the v0.5.2 apps.

## SteamVR and window capture

- For a game with its own spectator view, choose **Window capture**, select the visible game window and click **Start capture**. Keep it unminimized. Reopening the list stops capture.
- For SteamVR, start the runtime and game first. **SteamVR · raw eyes** uses a native compositor hook. **SteamVR · compositor** can include overlays. Check the preview for private information.
- Only use games and runtimes that allow capture hooks. Avoid protected or anti-cheat sessions. Use an explicit source instead of **Auto** to avoid its game auto-attachment behavior.

## OpenXR games

1. Choose **OpenXR · centered** or **OpenXR · headset**. VMT needs a compatible 64-bit D3D11 OpenXR game. SteamVR support alone does not establish OpenXR support.
2. For Steam, open **Camera → Steam launcher → Copy launch option**. Back up the game's existing Steam launch options. Paste the generated line in **Properties → General → Launch Options**. Keep game arguments after `%command%`. Start the game through Steam.
3. For a standalone game, use **Launch OpenXR game** and select the executable. Launching through VMT enables its layer for that process.
4. To verify reconstruction, select **Require depth** in centered mode. A black view can mean the game supplies no usable stereo depth. Check **Diagnostics** and the [OpenXR guide](OPENXR.md). Clear the option to allow fallback.

If capture causes stutter or unexpected headset movement, stop capture. Restore your Steam launch options and restart the game to unload the layer.

## Assetto Corsa

1. With Assetto Corsa closed and Custom Shaders Patch (CSP) installed, drag **VMT-AC-ContentManager.zip** into Content Manager. Verify the install queue includes both apps. If necessary, extract it into the Assetto Corsa root so the two folders are `apps/lua/VRMirrorCenterShot` and `apps/python/VMT_Camera`.
2. In **Settings → Assetto Corsa → Python Apps**, enable Python apps and **VMT_Camera**. Start a driving session.
3. In VMT, choose **Assetto Corsa · CSP**. Adjust camera resolution, frame cap and scene lights in Camera. Use Output to override the game FOV.
4. To disable the camera module at startup, uncheck **VMT_Camera** before the next session. The Windows package includes **AC-Setup.md** for the Lua loader and cockpit lighting.

## Unreal Engine

This experimental add-on is for permitted offline games. Compatibility depends on the game, renderer and loader. The ZIP does not contain UE4SS. Use a compatible [UE4SS installation](https://github.com/UE4SS-RE/RE-UE4SS/releases) with UEHelpers. Direct GPU sharing requires D3D11 on the same GPU as VMT.

1. Close the game. Merge the **Mods** folder from **VMT-Unreal-Probe-experimental.zip** into the existing UE4SS directory. Check for `Mods/VMTProbe/Scripts/main.lua` and `VmtUnrealBridge.dll` beside it.
2. Add `VMTProbe : 1` above the built-in keybinds in the existing `Mods/mods.txt`. Preserve all other entries. Start the game and enter a scene. Look for `Connect listener ready` in UE4SS.log.
3. Run **Start Unreal Output.bat**. Keep one supported game open and click **Connect to Unreal Game**. Adjust FOV, scale and frame cap live in Output. At 100% the camera follows OUTPUT's client size, subject to the allocation limits.
4. If direct sharing fails, disconnect and uncheck **Direct GPU sharing** before connecting again. This temporarily replaces the desktop mirror. The optional HUD setting changes local widget visibility during capture.
5. **Disconnect** stops rendering. To remove the probe, exit the game, remove its line from mods.txt and remove only the VMTProbe folder. See the [probe guide](unreal/README.md) for compatibility and troubleshooting.

## Help and removal

Check the status line and **Diagnostics** before sharing a report. Review logs for private data. The desktop log is `%TEMP%/VRMirrorTools.log`. Remove any Steam launch option first, close the apps, then delete the extracted VMT folder. Remove game add-ons separately.
