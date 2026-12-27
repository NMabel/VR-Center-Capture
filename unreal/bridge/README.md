# Live D3D11 bridge

Build the x64 VmtUnrealBridge and VmtDirectSmoke targets in CompositorHook/build (Release). Run VmtDirectSmoke.exe next to the DLL. It tests render-target binding, publication and heartbeat expiry using synthetic GPU frames. Run tools/package_vmt.py after both the native and desktop builds.

The Lua probe loads the adjacent DLL at startup to listen for the process-specific Connect event. Direct capture hooks initialize only on request. The bridge observes D3D11 render-target views. It selects a new single-sample target matching the requested size (OUTPUT client area by default) during capture and publishes on unbind using a PID-specific shared mapping. Dimensions are a heuristic. Other renderers, additional passes or an unrelated matching target can yield missing or incorrect frames. Verify OUTPUT before recording. No CPU image transfer or desktop window copy is required. Closing VMT stops requests. The dormant callbacks remain until the game exits.

# D3D11 snapshot transport

The Windows receiver is in src/UnrealShotSource.cs. VmtUnrealPublisher.h is a native sender for code that already owns the rendered D3D11 texture. No engine offsets, hooks or RHI pointers are obtained by this code. The UE4SS Lua probe cannot call this sender directly.

Use one producer and one VMT reader on the same adapter. Keep the publisher alive until the consumer has copied the frame. Check Requested() before rendering and call Publish(texture) from the immediate-context owner after rendering. Recreate the publisher on device changes. Source format is display-encoded 640 × 360 BGRA8, single sample, one mip. Both sides use a zero-timeout keyed mutex, dropping contended updates. The consumer makes a local GPU copy before releasing the mutex. The 32-byte session mapping holds magic, sequence, shared handle and two uptime timestamps in milliseconds. A stale reader heartbeat stops publication. This is a one-shot prototype with no frame pacing for continuous video.

## Test without Unreal

From the repository root in a Visual Studio x64 developer shell, compile with `cl /std:c++17 /EHsc unreal\bridge\Smoke.cpp d3d11.lib`. With VMT closed, run Smoke.exe, then open Start Unreal Output.bat within 15 seconds. The left-to-right red ramp and top-to-bottom green ramp have constant blue 67. The producer exits after one successful publication and an eight-second hold. The latest still remains on screen. Run without other VMT instances.

The test exercises the shared handle, consumer, copy and presentation. An in-game sender requires supported native access to the engine render target on its owning thread. This test does not measure game or headset performance.
