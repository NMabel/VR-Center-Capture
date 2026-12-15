# VR Center Capture

A lightweight OpenVR mirror for streaming, recording and desktop viewing. It opens a clean **OUTPUT** window and separate **Controls**. The mirror works on its own. OBS or another recorder is optional.

## Run

On Windows 10 2004 or newer (x64), install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0), extract the project and double-click `run.bat`. The first build needs internet access for NuGet packages and [Valve’s OpenVR DLL](https://github.com/ValveSoftware/openvr/tree/v2.15.6) (verified by SHA-256). No installer or prebuilt app executable is included.

## Choose a source

- **OpenVR compositor** requires a running OpenVR runtime with D3D11 mirror support, such as SteamVR. Its overlays may appear in the output.
- **Application / game window** works independently of OpenVR. Choose **Modern (Windows Graphics Capture)** or **Legacy (PrintWindow / BitBlt)**, choose a window, then click **Start**. Zoom and X/Y adjust the existing image. This source has no VR tracking or eye data.

Window mode starts black each session. Opening the list stops capture. If the target closes, is minimized, blocks capture or stops supplying frames, the output goes black on detection. A stalled feed can take a few seconds to detect. Switching back to OpenVR requires your confirmation. Some apps silently return black frames or draw their own overlays inside the selected window.

## Adjust the mirror live

- **Center** sets the offset to 100%. Pick the source eye and reset nudges to aim from the headset midpoint. **Left eye** and **Right eye** start at 0%. Adjust the offset, focus distance and horizontal FOV while running.
- Centering lines up objects at the chosen focus distance. Objects closer or farther away can still shift. A true center view at every depth requires the application to render that view. Stitch and Blend can show seams or double images.
- **X/Y nudges** move the camera right/up and are saved per eye. Switch between output pixels and millimetres (±250 mm). Pixel values change with FOV, focus and output width.
- **Level now** saves your comfortable headset tilt. Use 0% **Horizon lock** to keep natural head tilt or 100% to keep the horizon level. Motion smoothing is independent.

Double-click **OUTPUT** to toggle borderless. **F12** saves a PNG to `Pictures\VRCenterCapture`. To record, select **VR Center Capture - OUTPUT** in your recorder and keep it unminimized.

Settings live in `%AppData%\VRCenterCapture\settings.json`. For developer checks, run `run.bat --selftest` and `run.bat --synthetic .test-output\images`. Both work without a headset.

OpenVR bindings and runtime © Valve Corporation. See [Valve’s license](LICENSE-openvr.txt).
