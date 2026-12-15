using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CenterCapture
{
    public class EyeMixMode
    {
        public const int Stitch = 0;      // left eye on the left half, right eye on the right half, feathered seam
        public const int Blend = 1;       // 50/50 average of both reprojected eyes
        public const int LeftOnly = 2;    // internal (shader) only
        public const int RightOnly = 3;   // internal (shader) only
        public const int CenterCamera = 4; // one eye only, re-aimed to a centred straight-ahead camera and shifted toward the centre
    }

    public class Settings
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
        public int EyeMixMode { get; set; } = CenterCapture.EyeMixMode.CenterCamera;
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
        bool Stereo => EyeMixMode == CenterCapture.EyeMixMode.Stitch || EyeMixMode == CenterCapture.EyeMixMode.Blend;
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

        // Persist mode only. A window always requires a fresh selection.
        public bool WindowMode { get; set; }
        public bool LegacyCapture { get; set; }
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
        static string PathFile => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRCenterCapture", "settings.json");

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
            // Older versions had a single shared nudge. Keep it for every source.
            if (doc.RootElement.TryGetProperty("CenterNudgeXmm", out var x))
                s.LeftXmm = s.RightXmm = s.BothXmm = x.GetSingle();
            if (doc.RootElement.TryGetProperty("CenterNudgeYmm", out var y))
                s.LeftYmm = s.RightYmm = s.BothYmm = y.GetSingle();
            if (s.EyeMixMode == CenterCapture.EyeMixMode.LeftOnly || s.EyeMixMode == CenterCapture.EyeMixMode.RightOnly)
            {
                s.SourceEye = s.EyeMixMode - CenterCapture.EyeMixMode.LeftOnly;
                s.CenterOffset = 100;
                s.EyeMixMode = CenterCapture.EyeMixMode.CenterCamera;
            }
            if (s.EyeMixMode < 0 || s.EyeMixMode > CenterCapture.EyeMixMode.CenterCamera) s.EyeMixMode = CenterCapture.EyeMixMode.CenterCamera;
            s.SourceEye = Math.Clamp(s.SourceEye, 0, 1);
            s.CenterOffset = Math.Clamp(s.CenterOffset, 0, 100);
            s.FocusDistance = Math.Clamp(s.FocusDistance, 0.5f, 100f);
            s.OutputFovDeg = Math.Clamp(s.OutputFovDeg, 50, 140);
            s.OutputWidth = Math.Clamp(s.OutputWidth, 320, 7680);
            s.OutputHeight = Math.Clamp(s.OutputHeight, 240, 4320);
            s.HorizonLock = Math.Clamp(s.HorizonLock, 0, 100);
            s.LevelTrimDeg = Math.Clamp(s.LevelTrimDeg, -180, 180);
            s.WindowZoom = Math.Clamp(s.WindowZoom, 100, 400);
            s.WindowX = Math.Clamp(s.WindowX, -7680, 7680);
            s.WindowY = Math.Clamp(s.WindowY, -4320, 4320);
            static float Nudge(float mm) => Math.Clamp(mm, -MaxNudgeMm, MaxNudgeMm);
            s.LeftXmm = Nudge(s.LeftXmm); s.LeftYmm = Nudge(s.LeftYmm);
            s.RightXmm = Nudge(s.RightXmm); s.RightYmm = Nudge(s.RightYmm);
            s.BothXmm = Nudge(s.BothXmm); s.BothYmm = Nudge(s.BothYmm);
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
