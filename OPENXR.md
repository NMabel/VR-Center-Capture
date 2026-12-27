# OpenXR capture guide

## OpenXR performance and troubleshooting

Restart VMT and games after updating. The layer and desktop use version 5 of the local frame channel and must come from the same build. Keep Steam launch options pointed at the updated folder.

**Experimental capture.** Earlier OpenXR builds caused severe headset stutter and apparent viewpoint shifts during a live test. This build adds safeguards. Live headset performance still needs validation. If motion becomes unstable, pause capture or close VMT. Remove the Steam launch option and restart the game to unload the layer.

### Offline reconstruction lab

1. Restart the game through the new launcher and run the matching desktop. Select **OpenXR · centered → Color**. Wait for stereo depth. Enable **Require depth** to exclude estimated depth.
2. In **Diagnostics**, check the ordered composition layer list. A quad or cylinder is a separate surface. Its content could be a menu, video or another graphic. A projection-only frame cannot identify a HUD baked into color.
3. Select **Save reconstruction sample** once. Wait for the saved path in Diagnostics before closing VMT. Look under **Pictures/VRMirrorTools/Lab**. The desktop copies one existing stereo pair and the current OUTPUT before presentation. No extra game render or overlay texture copy is requested. This one-shot operation uses staging memory, can briefly affect frame timing and rejects samples over 96 MiB. Try lower capture scale or output dimensions if needed.
4. Close the game and VMT to isolate GPU load. Launch **Reconstruction Lab.bat**, select the saved sample.json and wait for a new analysis folder to open. For automation use `dotnet VRMirrorTools.dll --lab "path/to/sample.json"`. This mode does not open a headset session, load the OpenXR layer or request live frames.

**Keep samples private.** They include visible game and interface content, a tracking-space pose and layer geometry. VMT writes them locally. Review before sharing. Keep each sample folder together. The two little-endian RGBA16F files contain linear RGB and positive depth in metres packed in alpha, with nonpositive values invalid. These are post-scale renderer inputs. Masked or discarded source pixels cannot be recovered. The reference is the actual desktop frame, including the optional statistics overlay. Replay omits the live statistics overlay.

The manifest includes both eye transforms relative to Head, projection tangents, the output pose, FOV, preferred eye, quality and masking settings, estimated near plane if used and up to 16 ordered composition records. Space numbers are local to the frame. Flags are OpenXR bit fields. Views holds the projection view count or the overlay eye visibility enum. Quad dimensions are metres. Cylinder width and height store central angle in radians and aspect ratio, respectively. Overlay textures are not exported.

**Reading the analysis**

- Compare replay.png with reference.png. Performance, Balanced and Quality are rendered from identical inputs. Live desktop settings stay untouched.
- Coverage uses yellow for both eyes, green for left only, red for right only and black for neither. Confidence uses green for depth agreement, yellow for single-eye support, red for stereo disagreement and black for no sample. Disagreement requires both a 10% difference relative to the farther surface and more than 2 cm separation.
- Contribution shows the center sample selected before smoothing or gap repair. Green is left and red is right. Depth edges mark jumps to the right or lower neighbor. These diagnostics exclude the user crop and HUD patch. Edge neighborhood coverage measures valid samples around detected boundaries. It cannot establish geometric correctness.
- forward.png and forward-auto.png compare forward projection with and without automatic HUD protection. Both ignore manual HUD protection. Use replay.png for the saved configuration. In hud-detection.png red shows protection weight and green shows candidate disparity. forward-depth.png and forward-coverage.png show raw projected depth and support before gap repair. Confidence, contribution and depth edges describe inverse reconstruction.
- report.json includes forward depth-buffer bytes, raw forward missing coverage and forward timings alongside the input and reference byte count, missing coverage, stereo disagreement and the median of five GPU draw timings per preset. Null means unavailable. These exclude presentation, readback and game rendering. Benchmark again in an idle desktop environment before drawing performance conclusions.

### Start with a low capture cost

- Under **Output**, start with 30 capture FPS and 50% scale per dimension. The latter packs one quarter as many pixels per eye. OUTPUT size is independent. Lower the capture rate to reduce how often the game submits copies. Scaling reduces shared texture and processing costs, while source snapshots can still be full size.
- Keep headset protection, busy-frame skipping and stall detection on. With the memory limit at zero, protection uses one sixteenth of reported dedicated memory, bounded to 64–512 MiB, or 128 MiB when unreported. Where available it also checks the local DXGI budget with a 5% reserve. Estimates exclude driver overhead and other applications. A manual limit in MiB applies even when protection is off.
- The layer waits for a fresh desktop request before copying. It skips unstable stereo layouts and reversed poses. Minimize OUTPUT to suspend OpenXR and the Assetto Corsa camera by default. After a protective stop, lower capture cost and use **Reconnect**. Stalls can also come from loading screens or a busy desktop.
- Compare the same scene with capture off and on. Check runtime frame timing and dropped frames alongside Diagnostics. App interval is the time between OpenXR submissions. Copy, pack and read are CPU timings. Optional session-only GPU sampling measures the first snapshot and packing pass separately about once per second. It excludes other copies, runtime work and presentation. Pending means a valid result has yet to arrive. Keep a margin for recording software.

### OpenXR · centered quality

Select **OpenXR · centered** and open **Camera → Reconstruction**. Choose **Inverse · original** for the existing presets or **Forward · experimental** to project both eyes into separate depth buffers and select the closest surface. Inverse Performance remains the default. Forward runs on the desktop GPU and leaves the game's capture path unchanged. It adds 8 bytes per output pixel (7.03 MiB at 720p) for depth. Allocation above 96 MiB or a forward initialization failure falls back to inverse. Switch methods to retry. Wireframe uses inverse. Reconstructed depth and coverage follow the selected method.

**Detect HUD disparity · experimental** looks for neighboring high-contrast patches with matching stereo offsets over far depth. It copies a feathered strip from the preferred eye. This can improve readability but may shift scenery, clip text or flicker. It cannot separate already-composited text from the background. Manual HUD protection overrides detection. Leave detection off for the lowest forward cost.

The following presets apply to inverse reconstruction. Capture scale, FPS and memory limits stay independent under Output.

| Preset | Samples per output pixel | How it selects a surface |
| --- | --- | --- |
| Performance (default) | 1 | Use the preferred eye first and consult the other eye for gaps. |
| Balanced | 1 | Compare stereo depth and prefer a clearly nearer surface. Search a wider neighborhood for gaps. |
| Quality | 4 | Use the Balanced checks at four positions per pixel. This costs more GPU time. |

**Reconstruction** replaces the Economy checkbox. Performance and Balanced use one sample. Quality uses four. These presets apply to the inverse renderer. The preferred eye wins close depth matches. The gap repair requires samples on opposite sides and leaves large holes visible.

**Use runtime visibility masks** excludes hidden areas when the application enables XR_KHR_visibility_mask and the runtime supplies a usable contour. Diagnostics reports availability per eye. The layer caches the mask and refreshes it on mask-change events. Raw and linear eye previews remain available for comparison.

For menus or HUD elements baked into color without matching depth, try **Advanced → OpenXR · HUD protection**. This experimental option uses a soft-edged region from the preferred eye with rotation only. Adjust its width and vertical center. It also affects the scene behind the overlay, so leave it off unless needed. Depth and coverage diagnostics show the actual reconstruction without cosmetic repairs.

### Check stereo and depth

1. Copy the Steam option and keep any required game arguments separated by spaces after %command%. Start a compatible D3D11 OpenXR application. Choose **OpenXR · centered**.
2. In **Diagnostics**, check the game, runtime, layer PID, layout, eye dimensions and depth stage. A 4032 × 2240 side-by-side pair should report 2016 × 2240 per eye. A depth swapchain alone does not establish that the game attached depth to the projection. The extension line records what the application requested. Copy queued means a D3D11 copy was issued. It cannot verify the texture contents.
3. In **Camera → OUTPUT view**, compare both raw colors, then both raw depths. Raw depth shows unlinearized device Z sampled onto the color grid. Near values can be bright and most of a reversed-Z image can be almost black. MSAA raw previews show the minimum sample. Linear eye views use a logarithmic display of metric depth before reconstruction. These per-eye diagnostic views bypass the normal stereo gate. Return to Color with Require depth checked for a strict test.
4. With both attachments valid, compare **Reconstructed depth**, **Wireframe** and **Reconstruction coverage**. Coverage uses yellow for both eyes, red for right only, green for left only and black for neither. Force fallback is available in Color with Require depth off.
5. If both eyes say detached, the layer can inspect a unique fresh matching depth image. For a double-wide pair only, clear Require depth and Force fallback, then enable **Advanced → Try detached double-wide depth**. This session-only experiment assumes identical color/depth subrects, reversed Z, an infinite far plane and a near distance in millimetres (default 100). The near distance is an estimate, not a measurement. A wrong value changes parallax. Check the raw images first. The status says **Estimated reversed Z** during recovery. A missing, ambiguous, stale or differently sized pair cannot activate recovery. Require depth disables this estimate.
6. Save a capture report while the game is visible. If the game never releases depth, there is no depth texture for this path.

### Optional OpenXR provider flags

For builds that document support for `-vr -hmd=OpenXR`, enable **Force OpenXR flags** before copying the command. This replaces conflicting provider flags. The standard launcher preserves valid game arguments. Neither option adds OpenXR support to an application.

Diagnostics compares the wrapper's launch ID with the layer's inherited ID. A second PID can also mean a normal bootstrap process. A missing ID is inconclusive. The local file `%TEMP%/VMT-OpenXR-launch.txt` records only the last wrapped launch, PID, graphics arguments, normalization warning and correlation ID. Other arguments are redacted. Restore the original Steam options to stop using VMT.

## Test OpenXR with Steam

1. Extract the entire Windows ZIP to a stable location and run **Start VMT.bat**. Restart any game launched with the previous layer. Select **OpenXR · centered**.
2. Choose **Steam launcher… → Copy launch option**. In Steam, open the game's **Properties → General → Launch Options**. Save any existing options first. Paste VMT's command, keeping game arguments after `%command%`. Avoid combining multiple wrappers.
3. Enter the numeric Steam App ID from the store URL in VMT and click **Launch via Steam**. Steam Play also works once the option is set for that title. Choose the game's native OpenXR and D3D11 modes. A separate launcher that discards its environment can prevent capture.
4. Enable **Require depth** and enter gameplay. **Centered · stereo depth** means VMT received usable depth metadata and textures for both views and selected geometric reconstruction. A missing depth view turns OUTPUT black. A game can still submit a blank or inaccurate texture, so inspect the map.
5. Choose **OUTPUT view → Reconstructed depth**. Expect nearby objects to be brighter than the background. The grayscale range is logarithmic from 10 cm to 100 m. Magenta marks pixels without a reconstruction. **Wireframe** projects a 10 cm camera-space grid onto the depth surface. It does not expose the game's mesh. Both previews require stereo depth and will appear in recordings.
6. For comparison, return to **Color**, clear **Require depth**, and check **Force fallback**. Hold a hand in front of a distant object and toggle fallback while keeping your head still. Turn stabilization off for this comparison. Require depth is saved. Test previews and forced fallback reset on source changes or restart.
7. Open **Diagnostics → Save capture report…** to export the current game, PID, runtime, eye dimensions, DXGI formats, sample counts, depth direction, IPD and VMT output metrics. Check the file before sharing. Without a fresh frame, game telemetry is unavailable.

Restore the original Steam launch options to stop using the wrapper. Do this before moving or removing VMT. The wrapper is per game and remains configured even when VMT is closed. No global OpenXR registration is needed.

## OpenXR quick start

1. Extract the complete Windows ZIP and run **Start VMT.bat**. Select **OpenXR · centered** in the source list. Auto keeps its original capture order.
2. Close the game if it is already running. Choose **Launch OpenXR game…** and select its 64-bit executable. For launch arguments, run `"Start OpenXR.bat" "C:\Games\Example\Game.exe" <game arguments>` from the extracted folder. Use the game's OpenXR and D3D11 modes.
3. Check the status in Controls. **Centered · stereo depth** uses both eye poses and depth. **No depth** uses the fallback eye and a single focus plane. **OpenXR · headset** lets you compare either eye. Switch sources without restarting the game.
4. Switch away or exit VMT to stop requesting frames. The layer releases its capture textures when it sees the inactive request or a heartbeat timeout. Launch the game normally next time to omit the layer altogether.

The launcher sets the [OpenXR loader](https://registry.khronos.org/OpenXR/specs/1.1/loader.html) environment for the child process only. It leaves the system runtime and registry alone. Launchers that restart through another process may drop these settings. Use one game and one VMT instance at a time. Only use this with titles that permit API layers.

The layer reads the first supported stereo projection. Separate overlays, protected images, quad views, D3D12, Vulkan and OpenVR-only games are outside this path. Games must submit [composition depth](https://registry.khronos.org/OpenXR/specs/1.1/man/html/XrCompositionLayerDepthInfoKHR.html) for both eyes for geometric reconstruction. Engine choice alone does not determine support. Missing surfaces can leave holes around hands and cockpit edges. Reduce output FOV if borders are visible. Assetto Corsa's CSP camera remains available for a separately rendered scene.

The layer snapshots requested images before swapchain release. Stereo reconstruction transports half-float RGB and depth in metres. Single-eye color uses a compact 8-bit texture and skips unused depth. Both processes must use the same GPU.
