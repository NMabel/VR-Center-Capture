# Build and test VMT

Use a Windows x64 developer shell with the .NET 8 SDK, Visual Studio 2022 C++ tools, Windows SDK including x64 fxc, CMake 3.20+, Git and Python 3. The initial build downloads MinHook and the pinned OpenVR runtime.

```powershell
cmake -S CompositorHook -B CompositorHook/build -A x64
cmake --build CompositorHook/build --config Release --target VMTHook GameCaptureHook VMTOpenXRLayer VmtUnrealBridge
dotnet build VRMirrorTools.csproj -c Release
python tools/package_vmt.py
```

The three release archives are in `dist/`. For desktop-only development, `run.bat` builds and starts VMT. The Unreal add-on uses the separate VmtUnrealBridge target. See [native transport](unreal/bridge/README.md) for its isolated test.

## OpenXR development

Include the Windows SDK with x64 fxc.exe for the packing shader. The build uses the bundled Khronos headers. A game supplies its OpenXR loader and uses its installed runtime. No global layer installation is required. See INSTALL.md for launching games.

To test without a headset, close VMT and run these commands from a Visual Studio developer shell with a D3D11 hardware adapter. The test producer emulates downstream OpenXR calls and loads the built DLL. It is excluded from the distribution.

```powershell
dotnet build VRMirrorTools.csproj -c Release -o bin/xr
cmake --build CompositorHook/build --config Release --target VMTOpenXRSmoke
dotnet bin/xr/VRMirrorTools.dll --xr-test .test-output/xr CompositorHook/build/openxr/Release/VMTOpenXRSmoke.exe
```

For live validation, compare the headset and centered modes in a stereo D3D11 title. Check a nearby object against the background while turning your head. Verify the depth status, stop VMT, then reopen and reconnect. Check raw VR, compositor and CSP separately.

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
