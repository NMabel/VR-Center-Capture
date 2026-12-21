using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace VRMirrorTools
{
    public partial class Settings
    {
        public bool ProtectEdges { get; set; }
        public bool LockAspect { get; set; }
        public Dictionary<CaptureSource, JsonElement> CameraProfiles { get; set; } = new();

        // Keep capture permissions, window targets and shared output out of portable profiles.
        static readonly string[] CameraFields = (
            "SmoothingEnabled RotationSmoothing Responsiveness PositionSmoothing MaxDeviationDeg HorizonLock LevelTrimDeg " +
            "OutputFovDeg FocusDistance EyeMixMode SourceEye CenterOffset SeamFeather ProtectEdges " +
            "LeftXmm LeftYmm RightXmm RightYmm BothXmm BothYmm " +
            "CameraOffsetXmm CameraOffsetYmm CameraOffsetZmm CameraOffsetYawDeg CameraOffsetPitchDeg CameraOffsetRollDeg " +
            "CameraLimitXmm CameraLimitYmm CameraLimitZmm CameraLimitYawDeg CameraLimitPitchDeg CameraLimitRollDeg " +
            "GameNearZ GameFarZ CspCustomFov CspFov CspResolution CspFrameCap CspSceneLights WindowZoom WindowX WindowY"
        ).Split(' ');

        internal JsonElement Snapshot()
        {
            var values = CameraFields.ToDictionary(k => k, k => typeof(Settings).GetProperty(k).GetValue(this));
            return JsonSerializer.SerializeToElement(values);
        }

        internal void ApplyCamera(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(nameof(OutputFovDeg), out _))
                throw new JsonException("Invalid camera settings.");
            var safe = data.EnumerateObject().Where(x => CameraFields.Contains(x.Name)).ToDictionary(x => x.Name, x => x.Value);
            var parsed = Parse(JsonSerializer.Serialize(safe));
            foreach (var key in CameraFields)
            {
                var prop = typeof(Settings).GetProperty(key);
                prop.SetValue(this, prop.GetValue(parsed));
            }
        }

        internal void SwitchCamera(CaptureSource next)
        {
            if (Source == next) return;
            var current = Snapshot();
            CameraProfiles ??= new();
            CameraProfiles[Source] = current;
            if (CameraProfiles.TryGetValue(next, out var saved))
            {
                try { ApplyCamera(saved); }
                catch (Exception) { CameraProfiles.Remove(next); }
            }
            else
            {
                // First switch from a legacy profile seeds all modes from the original setup.
                foreach (var mode in Enum.GetValues<CaptureSource>()) CameraProfiles.TryAdd(mode, current);
            }
            Source = next;
        }

        internal string ExportCamera() => JsonSerializer.Serialize(new { VmtCamera = 1, Source = Source.ToString(), Camera = Snapshot() },
            new JsonSerializerOptions { WriteIndented = true });

        internal void ImportCamera(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("VmtCamera").GetInt32() != 1) throw new JsonException("Unsupported VMT profile.");
            ApplyCamera(root.GetProperty("Camera"));
        }

        internal void Stabilize(int mode)
        {
            SmoothingEnabled = mode != 0;
            if (mode is 0 or 4) return;
            (RotationSmoothing, PositionSmoothing, Responsiveness, MaxDeviationDeg) = mode switch
            {
                1 => (25, 20, 60, 5f),
                3 => (76, 65, 18, 16f),
                _ => (50, 40, 30, 10f)
            };
        }

        internal int Stabilization()
        {
            if (!SmoothingEnabled) return 0;
            var test = new Settings();
            for (int i = 1; i <= 3; ++i)
            {
                test.Stabilize(i);
                if (RotationSmoothing == test.RotationSmoothing && PositionSmoothing == test.PositionSmoothing &&
                    Responsiveness == test.Responsiveness && MaxDeviationDeg == test.MaxDeviationDeg) return i;
            }
            return 4;
        }

        internal void Preset(int index, bool ac)
        {
            int fov = index == 1 ? 105 : index == 2 ? 78 : 90;
            if (ac)
            {
                CspCustomFov = true;
                CspFov = fov;
                CspFrameCap = index == 1 ? 0 : index == 2 ? 30 : 60;
                return;
            }
            Stabilize(index == 1 ? 1 : index == 2 ? 3 : 2);
            HorizonLock = index == 1 ? 0 : index == 2 ? 100 : 65;
            OutputFovDeg = fov;
            ProtectEdges = index != 1;

        }
    }
}
