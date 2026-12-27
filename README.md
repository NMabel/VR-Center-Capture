# VR Mirror Tools

VR Mirror Tools (VMT) gives spectators a single view of your VR game in a Windows window called **OUTPUT**. Watch it on a monitor or capture it in OBS. Adjust the spectator view in a separate **Controls** window.

**[Download v0.7.0 for Windows](https://github.com/NMabel/VR-Center-Capture/releases/download/v0.7.0/VMT-Windows.zip)** · [Installation and upgrades](INSTALL.md) · [Changelog](CHANGELOG.md)

## Get started

1. Install the [.NET 8 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/en-us/download/dotnet/8.0). VMT requires 64-bit Windows 10 version 2004 or newer.
2. Extract **VMT-Windows.zip** into a writable folder. The default Auto source can attach hooks, so close protected games before running **Start VMT.bat**.
3. Choose a **Capture source**. For a quick test, choose **Window capture**, select a visible game window and click **Start capture**.
4. Use **Output** to set the window size and framing. In OBS, add **Window Capture** and select **VR Mirror Tools - OUTPUT**.

## Which source should I use?

| What you want | Choose | What to expect |
|---|---|---|
| A game's existing spectator window | Window capture | Shows the window you select. |
| A SteamVR headset view | SteamVR · raw eyes or compositor | Raw eyes capture before overlays. The compositor can show private dashboards and notifications. |
| A centered view from OpenXR | OpenXR · centered | Uses stereo depth in supported D3D11 games. Without it, VMT estimates the view. Choose **Require depth** to prevent fallback. |
| One OpenXR eye | OpenXR · headset | Choose the left or right eye. [Launch instructions](INSTALL.md#openxr-games) |
| A dedicated Assetto Corsa camera | Assetto Corsa · CSP | Install the [Content Manager add-on](INSTALL.md#assetto-corsa). |
| A dedicated Unreal camera | Unreal · third camera | Experimental. Requires the [UE4SS probe](INSTALL.md#unreal-engine) in a compatible offline game. |

**Auto** tries the Assetto Corsa camera, game capture, then VR. It can attach native hooks. Use hooks and mods only where permitted. Avoid protected and anti-cheat games.

A reconstructed view can show gaps or misplaced HUD elements. A dedicated camera renders the scene again and uses more GPU time. Start at 30 fps and reduce capture scale if the headset stutters.

[All three downloads](https://github.com/NMabel/VR-Center-Capture/releases/tag/v0.7.0) · [OpenXR diagnostics and offline lab](OPENXR.md) · [Build from source](BUILD.md)
