using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VRMirrorTools
{
    public class EyeMixMode
    {
        public const int Stitch = 0;      // left eye on the left half, right eye on the right half, feathered seam
        public const int Blend = 1;       // 50/50 average of both reprojected eyes
        public const int LeftOnly = 2;    // internal (shader) only
        public const int RightOnly = 3;   // internal (shader) only
        public const int CenterCamera = 4; // one eye only, re-aimed to a centred straight-ahead camera and shifted toward the centre
    }

    public enum XrPreview { Color, Depth, Wireframe, LeftColor, RightColor, LeftRaw, RightRaw, LeftLinear, RightLinear, Coverage }
    public enum CaptureSource { Auto, Window, AssettoCorsa, RawEyes, Compositor, OpenXrEyes, OpenXrCenter, Unreal }

    public partial class Settings
    {
        // ---- Smoothing ----
        public bool SmoothingEnabled { get; set; } = true;
        public int RotationSmoothing { get; set; } = 50;       // 0..100  (0 = almost raw, 100 = very heavy)
        public int Responsiveness { get; set; } = 30;         // 0..100  (how quickly smoothing relaxes during fast head motion)
        public int PositionSmoothing { get; set; } = 40;       // 0..100
        public float MaxDeviationDeg { get; set; } = 10f;      // smoothed view may never lag more than this behind the real head
        public int HorizonLock { get; set; } = 0;              // 0..100 % of roll removed
        public float LevelTrimDeg { get; set; }

        // ---- View ----
        public float OutputFovDeg { get; set; } = 95f;         // horizontal FOV of the output
        public float FocusDistance { get; set; } = 2.5f;       // metres, plane used when re-projecting the eyes to the centre
        public int EyeMixMode { get; set; } = VRMirrorTools.EyeMixMode.CenterCamera;
        public int SourceEye { get; set; } = 0;               // CenterCamera mode: 0 = left eye, 1 = right eye
        public int CenterOffset { get; set; } = 100;
        public bool DisplayMillimetres { get; set; }
        public const float MaxNudgeMm = 250;
        public float LeftXmm { get; set; }
        public float LeftYmm { get; set; }
        public float RightXmm { get; set; }
        public float RightYmm { get; set; }
        public float BothXmm { get; set; }
        public float BothYmm { get; set; }
        bool Stereo => EyeMixMode == VRMirrorTools.EyeMixMode.Stitch || EyeMixMode == VRMirrorTools.EyeMixMode.Blend;
        [JsonIgnore] public float CenterNudgeXmm
        {
            get => Stereo ? BothXmm : SourceEye == 1 ? RightXmm : LeftXmm;
            set { if (Stereo) BothXmm = value; else if (SourceEye == 1) RightXmm = value; else LeftXmm = value; }
        }
        [JsonIgnore] public float CenterNudgeYmm
        {
            get => Stereo ? BothYmm : SourceEye == 1 ? RightYmm : LeftYmm;
            set { if (Stereo) BothYmm = value; else if (SourceEye == 1) RightYmm = value; else LeftYmm = value; }
        }
        public int SeamFeather { get; set; } = 15;            // 0..100 %

        // ---- Camera rig (GoPro-style child of the HMD) ----
        // Offsets are in the HMD's local frame. X = right, Y = up, Z = forward.
        public float CameraOffsetXmm { get; set; }
        public float CameraOffsetYmm { get; set; }
        public float CameraOffsetZmm { get; set; }
        public float CameraOffsetYawDeg { get; set; }        // Y axis
        public float CameraOffsetPitchDeg { get; set; }      // X axis
        public float CameraOffsetRollDeg { get; set; }       // Z axis
        // Symmetric constraints: the effective offset on each axis is clamped to +/- its limit.
        public float CameraLimitXmm { get; set; } = Settings.DefaultCameraLimitMm;
        public float CameraLimitYmm { get; set; } = Settings.DefaultCameraLimitMm;
        public float CameraLimitZmm { get; set; } = Settings.DefaultCameraLimitMm;
        public float CameraLimitYawDeg { get; set; } = 180f;
        public float CameraLimitPitchDeg { get; set; } = 90f;
        public float CameraLimitRollDeg { get; set; } = 180f;
        public const float MaxCameraOffsetMm = 1000f;
        public const float DefaultCameraLimitMm = 500f;
        public const float MaxCameraYawRollDeg = 180f;
        public const float MaxCameraPitchDeg = 90f;

        // ---- Virtual culling mask (output stage) ----
        public bool MaskEnabled { get; set; } = false;
        public int MaskShape { get; set; } = 0;              // CullingMaskShape 0..8
        public bool MaskFill { get; set; } = false;          // false = fit, true = fill
        public int MaskSizePercent { get; set; } = 100;      // 10..200

        // ---- Tier 2 game capture depth range ----
        // 0 = use the near/far published by GameCaptureHook in the shared header.
        public float GameNearZ { get; set; }
        public float GameFarZ { get; set; }
        // Built-in game hook attachment: find the running D3D11 VR game and load
        // GameCaptureHook.dll into it (and again after the game restarts).
        public bool GameAutoAttach { get; set; } = true;
        // Optional process name or PID override; empty = automatic detection.
        public string GameProcessName { get; set; } = "";

        // Persist mode only. A window always requires a fresh selection.
        public bool CspCustomFov { get; set; }
        public int CspFov { get; set; } = 90;
        public int CspResolution { get; set; }
        public int CspFrameCap { get; set; } = 30;
        public bool CspSceneLights { get; set; } = true;
        [JsonIgnore] public bool IsOpenXr => Source is CaptureSource.OpenXrEyes or CaptureSource.OpenXrCenter;
        public int UnrealFov { get; set; } = 90;
        public int UnrealScale { get; set; } = 100;
        public int CaptureScale { get; set; } = 50;
        public int CaptureFps { get; set; } = 30;
        public int CaptureBudgetMiB { get; set; } = 0;
        public bool ProtectHeadset { get; set; } = true;
        public bool SkipBusy { get; set; } = true;
        public bool PauseOnStalls { get; set; } = true;
        public bool PauseMinimized { get; set; } = true;
        public bool SkipDuplicates { get; set; } = true;
        [JsonIgnore] public bool ProfileXrGpu { get; set; }
        public bool XrForward { get; set; }
        public bool XrAutoHud { get; set; }
        public bool XrVisibilityMask { get; set; } = true;
        public bool XrCompareDepth { get; set; }
        public bool XrHud { get; set; }
        public int XrHudSize { get; set; } = 24;
        public int XrHudY { get; set; } = 50;
        [JsonIgnore] public int XrQuality {
            get => !FastWarp ? 2 : XrCompareDepth ? 1 : 0;
            set { FastWarp=value!=2; XrCompareDepth=value!=0; }
        }
        public bool FastWarp { get; set; } = true;
        [JsonIgnore] public bool CapturePaused { get; set; }
        public bool RequireXrDepth { get; set; }
        public uint SteamAppId { get; set; }
        [JsonIgnore] public bool ForceXrFallback { get; set; }
        [JsonIgnore] public bool XrManualDepth { get; set; }
        [JsonIgnore] public int XrNearMm { get; set; } = 100;
        [JsonIgnore] public XrPreview XrView { get; set; }
        public CaptureSource Source { get; set; }
        // Preserve the legacy settings key for existing window capture profiles.
        public bool WindowMode
        {
            get => Source == CaptureSource.Window;
            set { if (value) Source = CaptureSource.Window; else if (WindowMode) Source = CaptureSource.Auto; }
        }
        public bool RawEyeHookMode { get; set; } = true;
        public int WindowZoom { get; set; } = 100;
        public int WindowX { get; set; }
        public int WindowY { get; set; }

        // ---- Output window ----
        public int OutputWidth { get; set; } = 1920;
        public int OutputHeight { get; set; } = 1080;
        public bool Borderless { get; set; } = false;
        public bool VSync { get; set; } = true;
        public int OutputFpsCap { get; set; } = 60;           // limits GPU use: the capture only renders this many frames/s
        public bool OutputTopMost { get; set; } = false;

        // -------------------------------------------------------------------
        // Portable: keep settings next to the application instead of in AppData.
        static string PathFile => System.IO.Path.Combine(AppContext.BaseDirectory, "settings.json");

        public static Settings Load()
        {
            try
            {
                return Parse(File.ReadAllText(PathFile));
            }
            catch (FileNotFoundException) { return new Settings(); }
            catch (DirectoryNotFoundException) { return new Settings(); }
            catch { return new Settings { WindowMode = true }; } // Unreadable settings must not expose the mirror.
        }

        internal static Settings Parse(string json)
        {
            var s = JsonSerializer.Deserialize<Settings>(json) ?? throw new JsonException();
            using var doc = JsonDocument.Parse(json);
            s.CspFov = Math.Clamp(s.CspFov, 40, 120);
            if ((uint)s.CspResolution >= CspControl.Sizes.Length) s.CspResolution = 0;
            s.XrHudSize=Math.Clamp(s.XrHudSize,5,80);
            s.XrHudY=Math.Clamp(s.XrHudY,0,100);
            if(!s.FastWarp) s.XrCompareDepth=true;
            s.UnrealFov=Math.Clamp(s.UnrealFov,50,140);
            s.UnrealScale=Math.Clamp(s.UnrealScale,25,200);
            s.CaptureScale=Math.Clamp(s.CaptureScale,25,100);
            s.CaptureFps=Math.Clamp(s.CaptureFps,5,120);
            s.CaptureBudgetMiB=Math.Clamp(s.CaptureBudgetMiB,0,4096);
            s.CspFrameCap = Math.Clamp(s.CspFrameCap, 0, 120);
            if (!Enum.IsDefined(s.Source)) s.Source = CaptureSource.Window;
            // Older versions had a single shared nudge. Keep it for every source.
            if (doc.RootElement.TryGetProperty("CenterNudgeXmm", out var x))
                s.LeftXmm = s.RightXmm = s.BothXmm = x.GetSingle();
            if (doc.RootElement.TryGetProperty("CenterNudgeYmm", out var y))
                s.LeftYmm = s.RightYmm = s.BothYmm = y.GetSingle();
            if (s.EyeMixMode == VRMirrorTools.EyeMixMode.LeftOnly || s.EyeMixMode == VRMirrorTools.EyeMixMode.RightOnly)
            {
                s.SourceEye = s.EyeMixMode - VRMirrorTools.EyeMixMode.LeftOnly;
                s.CenterOffset = 100;
                s.EyeMixMode = VRMirrorTools.EyeMixMode.CenterCamera;
            }
            if (s.EyeMixMode < 0 || s.EyeMixMode > VRMirrorTools.EyeMixMode.CenterCamera) s.EyeMixMode = VRMirrorTools.EyeMixMode.CenterCamera;
            s.SourceEye = Math.Clamp(s.SourceEye, 0, 1);
            s.CenterOffset = Math.Clamp(s.CenterOffset, 0, 100);
            s.FocusDistance = Math.Clamp(s.FocusDistance, 0.5f, 100f);
            s.OutputFovDeg = Math.Clamp(s.OutputFovDeg, 50, 140);
            s.OutputWidth = Math.Clamp(s.OutputWidth, 320, 7680);
            s.OutputHeight = Math.Clamp(s.OutputHeight, 240, 4320);
            s.RotationSmoothing = Math.Clamp(s.RotationSmoothing,0,100);
            s.PositionSmoothing = Math.Clamp(s.PositionSmoothing,0,100);
            s.Responsiveness = Math.Clamp(s.Responsiveness,0,100);
            s.MaxDeviationDeg = Math.Clamp(s.MaxDeviationDeg,1,30);
            s.OutputFpsCap = Math.Clamp(s.OutputFpsCap,15,144);
            s.SeamFeather = Math.Clamp(s.SeamFeather,0,100);
            s.HorizonLock = Math.Clamp(s.HorizonLock, 0, 100);
            s.LevelTrimDeg = Math.Clamp(s.LevelTrimDeg, -180, 180);
            s.WindowZoom = Math.Clamp(s.WindowZoom, 100, 400);
            s.WindowX = Math.Clamp(s.WindowX, -7680, 7680);
            s.WindowY = Math.Clamp(s.WindowY, -4320, 4320);
            static float Nudge(float mm) => Math.Clamp(mm, -MaxNudgeMm, MaxNudgeMm);
            s.LeftXmm = Nudge(s.LeftXmm); s.LeftYmm = Nudge(s.LeftYmm);
            s.RightXmm = Nudge(s.RightXmm); s.RightYmm = Nudge(s.RightYmm);
            s.BothXmm = Nudge(s.BothXmm); s.BothYmm = Nudge(s.BothYmm);

            s.CameraLimitXmm = Math.Clamp(s.CameraLimitXmm, 0, MaxCameraOffsetMm);
            s.CameraLimitYmm = Math.Clamp(s.CameraLimitYmm, 0, MaxCameraOffsetMm);
            s.CameraLimitZmm = Math.Clamp(s.CameraLimitZmm, 0, MaxCameraOffsetMm);
            s.CameraLimitYawDeg = Math.Clamp(s.CameraLimitYawDeg, 0, MaxCameraYawRollDeg);
            s.CameraLimitPitchDeg = Math.Clamp(s.CameraLimitPitchDeg, 0, MaxCameraPitchDeg);
            s.CameraLimitRollDeg = Math.Clamp(s.CameraLimitRollDeg, 0, MaxCameraYawRollDeg);
            s.CameraOffsetXmm = Math.Clamp(s.CameraOffsetXmm, -s.CameraLimitXmm, s.CameraLimitXmm);
            s.CameraOffsetYmm = Math.Clamp(s.CameraOffsetYmm, -s.CameraLimitYmm, s.CameraLimitYmm);
            s.CameraOffsetZmm = Math.Clamp(s.CameraOffsetZmm, -s.CameraLimitZmm, s.CameraLimitZmm);
            s.CameraOffsetYawDeg = Math.Clamp(s.CameraOffsetYawDeg, -s.CameraLimitYawDeg, s.CameraLimitYawDeg);
            s.CameraOffsetPitchDeg = Math.Clamp(s.CameraOffsetPitchDeg, -s.CameraLimitPitchDeg, s.CameraLimitPitchDeg);
            s.CameraOffsetRollDeg = Math.Clamp(s.CameraOffsetRollDeg, -s.CameraLimitRollDeg, s.CameraLimitRollDeg);

            s.MaskShape = Math.Clamp(s.MaskShape, 0, CullingMaskMath.ShapeCount - 1);
            s.MaskSizePercent = Math.Clamp(s.MaskSizePercent, CullingMaskMath.MinSizePercent, CullingMaskMath.MaxSizePercent);
            s.GameNearZ = s.GameNearZ > 0 ? Math.Clamp(s.GameNearZ, 0.001f, 100000f) : 0f;
            s.GameFarZ = s.GameFarZ > 0 ? Math.Clamp(s.GameFarZ, 0.01f, 10000000f) : 0f;
            if (s.GameNearZ > 0 && s.GameFarZ > 0 && s.GameFarZ <= s.GameNearZ) s.GameFarZ = 0;
            s.GameProcessName = (s.GameProcessName ?? "").Trim();
            if (s.GameProcessName.Length > 128) s.GameProcessName = s.GameProcessName.Substring(0, 128);
            return s;
        }

        public bool Save()
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathFile));
                string tmp = PathFile + "." + Environment.ProcessId + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, PathFile, true);
                return true;
            }
            catch { return false; }
        }
    }
}
