using System;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace VRMirrorTools
{
    internal static class CameraTests
    {
        internal static bool Run(StringBuilder report)
        {
            bool ok = true;
            void Check(bool condition, string name)
            {
                if (condition) return;
                report.AppendLine("Camera failed: " + name);
                ok = false;
            }

            Check(UnrealLive.ScaledSize(1280,720,100)==(1280,720) &&
                UnrealLive.ScaledSize(2560,1080,100)==(2560,1080) &&
                UnrealLive.ScaledSize(2560,1080,50)==(1280,540) &&
                UnrealLive.ScaledSize(1280,720,200)==(2560,1440) &&
                UnrealLive.ScaledSize(8192,8192,200)==(4096,4096) &&
                UnrealLive.ScaledSize(1001,777,75)==(751,583),"Unreal client scaling");

            foreach (var flags in new[]{"-nohmd -vr -hmd=OpenXR","-vr -hmd=SteamVR -vr -hmd=OpenXR","-vr -hmd=SteamVR-vr -hmd=OpenXR"})
                Check(string.Join(" ",OpenXrLauncher.Normalize(true,("-keep "+flags).Split(' '),out _))=="-keep -vr -hmd=OpenXR","Provider "+flags);
            Check(string.Join(" ",OpenXrLauncher.Normalize(false,new[]{"-usehmd","-custom","-option"},out _))=="-usehmd -custom -option","Custom flags");
            var xrPreset=new Settings { CaptureScale=35, CaptureFps=24 };
            foreach(int preset in new[]{0,1,2,0}) {
                xrPreset.XrQuality=preset;
                Check(xrPreset.FastWarp==(preset!=2) && xrPreset.XrCompareDepth==(preset!=0) &&
                    xrPreset.XrQuality==preset && xrPreset.CaptureScale==35 && xrPreset.CaptureFps==24 &&
                    xrPreset.ProtectHeadset && xrPreset.SkipBusy && xrPreset.PauseOnStalls,"XR quality controls");
            }
            Check((OpenXrSource.Options(xrPreset,true)&32768)!=0 &&
                (OpenXrSource.Options(xrPreset,false)&32768)==0,"Centered mask isolation");
            Check(OpenXrSource.LayoutOk, "OpenXR frame layout");
            var eye = new OpenXrSource.Eye { Orientation=Quaternion.Identity, Position=new Vector3(1,2,3),
                Left=-0.9f, Right=0.7f, Down=-0.6f, Up=0.8f };
            var right = eye;
            right.Position.X += 0.064f;
            var xr = OpenXrSource.PoseFrame(eye,right,1_000_000_000);
            Check(eye.Valid && Math.Abs(xr.Head.P.X-1.032f)<1e-5f && Math.Abs(xr.EyeToHeadR.P.X-.032f)<1e-5f &&
                xr.IntrL.Down>0 && xr.IntrL.Left<0 && xr.RenderTime==1, "OpenXR midpoint and FOV");
            var profile = new Settings { Source = CaptureSource.RawEyes, OutputFovDeg = 88 };
            profile.SwitchCamera(CaptureSource.Compositor);
            profile.OutputFovDeg = 104;
            profile.SwitchCamera(CaptureSource.AssettoCorsa);
            profile.CspResolution = 5;
            profile = Settings.Parse(JsonSerializer.Serialize(profile));
            profile.SwitchCamera(CaptureSource.RawEyes);
            Check(profile.OutputFovDeg == 88, "raw profile");
            profile.SwitchCamera(CaptureSource.Compositor);
            Check(profile.OutputFovDeg == 104, "compositor profile");
            profile.SwitchCamera(CaptureSource.AssettoCorsa);
            Check(profile.CspResolution == 5, "AC profile");
            var imported = new Settings { Source = CaptureSource.Window, OutputWidth = 900, GameAutoAttach = false };
            imported.ImportCamera(profile.ExportCamera());
            Check(imported.CspResolution == 5 && imported.WindowMode && imported.OutputWidth == 900 && !imported.GameAutoAttach,
                "portable camera excludes permissions and output");
            for (int mode = 0; mode < 4; mode++) { imported.Stabilize(mode); Check(imported.Stabilization() == mode, "motion preset"); }
            var styles = new Settings();
            styles.Preset(2, true);
            Check(styles.CspFrameCap == 30 && styles.CspFov == 78 && styles.OutputFovDeg == 95, "AC preset isolation");
            styles.Preset(1, false);
            Check(styles.CspFrameCap == 30 && styles.OutputFovDeg == 105, "VR preset isolation");
            var symmetric = CameraMath.FromRaw(-1, 1, -1, 1);
            Check(CameraMath.SafeScale(Pose.Identity, symmetric, 0.7f, 1, 2) == 1, "safe view unchanged");
            float crop = CameraMath.SafeScale(Pose.Identity, symmetric, 1.2f, 1, 2);
            Check(crop > 0.79f && crop < 0.81f, "crop protects texture edges");
            var k = CameraMath.FromRaw(-1.3f, 0.9f, -1.1f, 1.4f);
            Check(k.Left == -1.3f && k.Right == 0.9f && k.Up == 1.4f && k.Down == 1.1f,
                "unequal OpenVR vertical projection bounds");

            var s = new Settings { OutputFovDeg = 95, FocusDistance = 2.5f, OutputWidth = 1920 };
            Check(MathF.Abs(CameraMath.PixelsPerMm(s) * 4.5f - 1.58342f) < 0.0001f, "4.5 mm calibration");
            s.OutputFovDeg = 90;
            s.OutputWidth = 2000;
            s.FocusDistance = 1;
            Check(MathF.Abs(CameraMath.PixelsPerMm(s) - 1f) < 0.0001f, "one pixel per mm");
            s.FocusDistance = 2;
            Check(MathF.Abs(CameraMath.PixelsPerMm(s) - 0.5f) < 0.0001f, "focus change");

            // Deliberately asymmetric eyes. The midpoint is 2, 3, -10 mm in head space.
            var frame = new HmdFrame
            {
                Head = Pose.Identity,
                EyeToHeadL = new Pose { P = new Vector3(-0.030f, 0.002f, -0.012f), Q = Quaternion.CreateFromYawPitchRoll(0.1f, 0, 0) },
                EyeToHeadR = new Pose { P = new Vector3(0.034f, 0.004f, -0.008f), Q = Quaternion.CreateFromYawPitchRoll(-0.1f, 0, 0) }
            };
            var view = new Pose { P = new Vector3(1, 2, 3), Q = Quaternion.CreateFromYawPitchRoll(MathF.PI / 2, 0, 0) };
            void Expect(int eye, int offset, float x, float y, float z)
            {
                s.SourceEye = eye;
                s.CenterOffset = offset;
                var camera = CameraMath.OutputCamera(frame, view, s);
                // A 90 degree yaw maps (x,y,z) to (z,y,-x).
                var expected = view.P + new Vector3(z, y, -x) * 0.001f;
                Check(Vector3.Distance(camera.P, expected) < 1e-5f && camera.Q == view.Q,
                    $"mode {s.EyeMixMode}, eye {eye}, offset {offset}%, expected {expected}, got {camera.P}");
            }
            s.EyeMixMode = EyeMixMode.CenterCamera;
            Expect(0, 0, -30, 2, -12);
            Expect(1, 0, 34, 4, -8);
            Expect(0, 50, -14, 2.5f, -11);
            Expect(1, 50, 18, 3.5f, -9);
            Expect(0, 100, 2, 3, -10);
            Expect(1, 100, 2, 3, -10);
            s.CenterNudgeXmm = -250;
            s.CenterNudgeYmm = 250;
            Expect(1, 100, -248, 253, -10);
            s.CenterNudgeXmm = s.CenterNudgeYmm = 0;
            s.EyeMixMode = EyeMixMode.Stitch;
            Expect(0, 0, 2, 3, -10);
            s.EyeMixMode = EyeMixMode.Blend;
            Expect(1, 50, 2, 3, -10);

            // Tier 2 always renders one centred mono camera from both eyes:
            // stereo eye-mix, centre-offset and OpenVR view nudge settings must
            // not move it; only the Camera rig applies.
            s.EyeMixMode = EyeMixMode.Stitch;
            s.SourceEye = 1;
            s.CenterOffset = 0;
            s.RightXmm = 125;
            s.RightYmm = -60;
            var gameCam = CameraMath.GameOutputCamera(frame, view, s);
            var midExpected = view.P + new Vector3(-10, 3, -2) * 0.001f;
            Check(Vector3.Distance(gameCam.P, midExpected) < 1e-5f && gameCam.Q == view.Q,
                "Tier 2 centred camera ignores eye mix and view nudge");
            s.RightXmm = s.RightYmm = 0;
            s.CameraOffsetXmm = 100;
            s.CameraOffsetYmm = 50;
            s.CameraOffsetZmm = 25;
            var rigged = CameraMath.GameOutputCamera(frame, view, s);
            // local midpoint (2,3,-10) mm + rig (+X 100, +Y 50, forward 25 = -25 Z) mm,
            // yawed 90 deg: (x,y,z)->(z,y,-x)
            var rigExpected = view.P + new Vector3(-35, 53, -102) * 0.001f;
            Check(Vector3.Distance(rigged.P, rigExpected) < 1e-5f,
                "Tier 2 centred camera follows camera rig offset");

            var migrated = Settings.Parse("""{"EyeMixMode":3,"CenterNudgeXmm":4.5,"CenterNudgeYmm":-6}""");
            Check(migrated.EyeMixMode == EyeMixMode.CenterCamera && migrated.SourceEye == 1 &&
                  migrated.CenterOffset == 100 && migrated.CenterNudgeXmm == 4.5f && migrated.CenterNudgeYmm == -6,
                "legacy right eye settings");
            migrated.CenterNudgeXmm = 250;
            migrated.CenterNudgeYmm = -125;
            migrated.SourceEye = 0;
            Check(migrated.CenterNudgeXmm == 4.5f && migrated.CenterNudgeYmm == -6, "independent left eye");
            migrated.EyeMixMode = EyeMixMode.Blend;
            Check(migrated.CenterNudgeXmm == 4.5f && migrated.CenterNudgeYmm == -6, "shared stereo migration");
            migrated.CenterNudgeXmm = -80;
            migrated.WindowMode = true;
            migrated.WindowZoom = 150;
            var saved = Settings.Parse(JsonSerializer.Serialize(migrated));
            Check(saved.WindowMode && saved.WindowZoom == 150 &&
                  saved.EyeMixMode == EyeMixMode.Blend && saved.CenterNudgeXmm == -80, "window and stereo settings");
            Check(new Settings().RawEyeHookMode, "raw eye hook enabled by default");
            var camera = new Settings { CspCustomFov = true, CspFov = 80, CspFrameCap = 30, CspSceneLights = false };
            Check(CspControl.Payload(camera) == 0x4F50, "Auto sends camera settings");
            camera.Source = CaptureSource.AssettoCorsa;
            Check(CspControl.Payload(camera) == 0x4F50 && CspControl.Payload(camera, true) == 0, "AC and compositor override");
            string testChannel = @"Local\VMT_Test_" + Guid.NewGuid();
            using (var sender = new CspControl(testChannel))
            {
                sender.Update(0, camera, false);
                using var map = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(testChannel);
                using var reader = map.CreateViewAccessor(0, 4);
                Check(reader.ReadUInt32(0) == 0x56014F50, "camera control word");
                camera.CspResolution = 3;
                sender.Update(0.01, camera, false);
                Check(reader.ReadUInt32(0) == 0x56624F50 && camera.OutputWidth == new Settings().OutputWidth,
                    "independent spectator resolution");
                foreach (var source in new[] { CaptureSource.RawEyes, CaptureSource.Compositor, CaptureSource.Window, CaptureSource.OpenXrEyes, CaptureSource.OpenXrCenter })
                {
                    camera.Source = source;
                    sender.Update(0.01, camera, false);
                    Check(reader.ReadUInt32(0) == 0x56030000, "camera paused for " + source);
                }
            }
            Check(Settings.Parse("""{"WindowMode":true}""").Source == CaptureSource.Window, "legacy window source");
            Check(Settings.Parse("""{"WindowMode":false}""").Source == CaptureSource.Auto, "legacy auto source");
            foreach (var source in Enum.GetValues<CaptureSource>())
                Check(Settings.Parse(JsonSerializer.Serialize(new Settings { Source = source })).Source == source,
                    "source round trip " + source);
            saved.EyeMixMode = EyeMixMode.CenterCamera;
            saved.SourceEye = 1;
            Check(saved.CenterNudgeXmm == 250 && saved.CenterNudgeYmm == -125, "extended nudge round trip");
            var clamped = Settings.Parse("""{"CenterOffset":50,"LeftXmm":-300,"LeftYmm":300}""");
            Check(clamped.CenterOffset == 50 && clamped.CenterNudgeXmm == -250 && clamped.CenterNudgeYmm == 250,
                "preserve offset and clamp nudges");

            foreach (bool rev in new[] { false, true })
            {
                bool roundTrip = true;
                foreach (float d in new[] { 0.1f, 0.25f, 0.5f, 0.7f, 1.2f, 2.5f, 6f, 25f, 100f })
                {
                    float z = DepthWarp.EncodeDepth(d, 0.1f, 100f, rev);
                    float back = DepthWarp.LinearizeDepth(z, 0.1f, 100f, rev);
                    if (MathF.Abs(back - d) > 0.001f * d) { roundTrip = false; break; }
                }
                Check(roundTrip, rev ? "reversed-Z depth round trip" : "forward-Z depth round trip");
            }

            if (ok) report.AppendLine("Camera geometry and units PASS");
            return ok;
        }
    }
}
