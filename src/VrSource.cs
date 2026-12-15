using System;
using System.Runtime.InteropServices;
using System.Text;
using SharpDX.Direct3D11;
using Valve.VR;

namespace CenterCapture
{
    public struct EyeIntrinsics
    {
        // tangents of the half-angles, all positive except Left (negative)
        public float Left, Right, Up, Down;
    }

    public struct HmdFrame
    {
        public Pose Head;               // raw render pose of the HMD in tracking space
        public double RenderTime;       // seconds in the compositor clock, or 0 when unavailable
        public Pose EyeToHeadL, EyeToHeadR;
        public EyeIntrinsics IntrL, IntrR;
    }

    /// <summary>Owns the OpenVR connection: SteamVR lifetime, HMD poses, and the compositor mirror textures.</summary>
    public class VrSource
    {
        CVRSystem _sys;
        CVRCompositor _comp;
        readonly TrackedDevicePose_t[] _render = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        readonly TrackedDevicePose_t[] _game = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        double _nextConnectTry, _nextMirrorTry;
        IntPtr _srvPtrL, _srvPtrR;

        public ShaderResourceView MirrorL { get; private set; }
        public ShaderResourceView MirrorR { get; private set; }
        public bool MirrorIsSrgb { get; private set; }
        public string MirrorInfo { get; private set; } = "";
        public string HmdName { get; private set; } = "";
        public string Status { get; private set; } = "Starting...";
        public bool Connected => _sys != null;
        public bool HasMirror => MirrorL != null || MirrorR != null;
        public int PreferredAdapter { get; private set; } = -1;

        /// <summary>Call every frame. Handles (re)connecting to SteamVR and its quit events.</summary>
        public void Update(double now)
        {
            if (_sys == null)
            {
                if (now < _nextConnectTry) return;
                _nextConnectTry = now + 1.0;
                TryConnect();
                return;
            }

            var ev = new VREvent_t();
            uint size = (uint)Marshal.SizeOf(typeof(VREvent_t));
            while (_sys.PollNextEvent(ref ev, size))
            {
                var t = (EVREventType)ev.eventType;
                if (t == EVREventType.VREvent_Quit || t == EVREventType.VREvent_ProcessQuit)
                {
                    Disconnect("Waiting for the OpenVR runtime to restart...");
                    return;
                }
            }
        }

        void TryConnect()
        {
            if (!OpenVR.IsRuntimeInstalled())
            {
                Status = "OpenVR runtime not found.";
                return;
            }
            var err = EVRInitError.None;
            // Background: we never submit frames; we only observe. Does not launch SteamVR by itself.
            var sys = OpenVR.Init(ref err, EVRApplicationType.VRApplication_Background);
            if (err != EVRInitError.None || sys == null)
            {
                Status = "Waiting for OpenVR... (" + err + ")";
                return;
            }
            _sys = sys;
            _comp = OpenVR.Compositor;
            if (_comp == null)
            {
                double retry = _nextConnectTry;
                Disconnect("OpenVR compositor unavailable. Check the active runtime.");
                _nextConnectTry = retry;
                return;
            }

            var sb = new StringBuilder(256);
            var perr = ETrackedPropertyError.TrackedProp_Success;
            _sys.GetStringTrackedDeviceProperty(OpenVR.k_unTrackedDeviceIndex_Hmd,
                ETrackedDeviceProperty.Prop_ModelNumber_String, sb, (uint)sb.Capacity, ref perr);
            HmdName = perr == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : "HMD";

            int adapter = -1;
            try { _sys.GetDXGIOutputInfo(ref adapter); } catch { }
            PreferredAdapter = adapter;

            Status = "Connected to OpenVR (" + HmdName + ")";
            _nextMirrorTry = 0;
        }

        void Disconnect(string status)
        {
            ReleaseMirror();
            try { OpenVR.Shutdown(); } catch { }
            _sys = null; _comp = null;
            Status = status;
            _nextConnectTry = 0;
        }

        /// <summary>Ask the compositor for its per-eye mirror textures (the same images the SteamVR "VR View" shows).</summary>
        public bool TryAcquireMirror(double now, Device dev)
        {
            if (_comp == null) return false;
            if (MirrorL != null && MirrorR != null) return true;
            if (now < _nextMirrorTry) return HasMirror;
            _nextMirrorTry = now + 1.0;

            // Some runtimes expose one eye before the other. Retry only the missing texture.
            // The compositor owns these references. Hand them back via ReleaseMirrorTextureD3D11.
            ShaderResourceView Acquire(EVREye eye, out IntPtr pointer)
            {
                pointer = IntPtr.Zero;
                var error = _comp.GetMirrorTextureD3D11(eye, dev.NativePointer, ref pointer);
                if (error == EVRCompositorError.None && pointer != IntPtr.Zero)
                    return new ShaderResourceView(pointer);
                pointer = IntPtr.Zero;
                Status = "Waiting for " + HmdName + " mirror textures (" + error + "). Is a VR application running?";
                return null;
            }
            MirrorL ??= Acquire(EVREye.Eye_Left, out _srvPtrL);
            MirrorR ??= Acquire(EVREye.Eye_Right, out _srvPtrR);
            if (!HasMirror) return false;

            var first = MirrorL ?? MirrorR;
            try
            {
                var fmt = first.Description.Format;
                MirrorIsSrgb = fmt.ToString().IndexOf("SRgb", StringComparison.OrdinalIgnoreCase) >= 0;
                using (var res = first.Resource)
                using (var tex = res.QueryInterface<Texture2D>())
                    MirrorInfo = tex.Description.Width + "x" + tex.Description.Height + " " + fmt;
            }
            catch (Exception ex) { MirrorInfo = "(unknown: " + ex.Message + ")"; }

            Status = "Capturing " + HmdName + " compositor";
            return true;
        }

        public void ReleaseMirror()
        {
            if (_comp != null)
            {
                if (_srvPtrL != IntPtr.Zero) try { _comp.ReleaseMirrorTextureD3D11(_srvPtrL); } catch { }
                if (_srvPtrR != IntPtr.Zero) try { _comp.ReleaseMirrorTextureD3D11(_srvPtrR); } catch { }
            }
            _srvPtrL = _srvPtrR = IntPtr.Zero;
            MirrorL = MirrorR = null;
            MirrorInfo = "";
            _nextMirrorTry = 0;
        }

        /// <summary>The pose the game rendered the last eye images with, plus current eye geometry.</summary>
        public bool TryGetFrame(out HmdFrame f)
        {
            f = default;
            if (_sys == null || _comp == null) return false;
            // Prefer the pose used for the rendered frame over a prediction for the next one.
            // The shared mirror itself has no frame ID, so this is still best effort.
            var timing = new Compositor_FrameTiming { m_nSize = (uint)Marshal.SizeOf<Compositor_FrameTiming>() };
            TrackedDevicePose_t p;
            if (_comp.GetFrameTiming(ref timing, 0) && timing.m_flSystemTimeInSeconds > 0 &&
                timing.m_HmdPose.bPoseIsValid && timing.m_HmdPose.eTrackingResult == ETrackingResult.Running_OK)
            {
                p = timing.m_HmdPose;
                f.RenderTime = timing.m_flSystemTimeInSeconds;
            }
            else
            {
                if (_comp.GetLastPoses(_render, _game) != EVRCompositorError.None) return false;
                p = _render[OpenVR.k_unTrackedDeviceIndex_Hmd];
                if (!p.bPoseIsValid || p.eTrackingResult != ETrackingResult.Running_OK) return false;
            }

            f.Head = Pose.FromHmd(p.mDeviceToAbsoluteTracking);
            f.EyeToHeadL = Pose.FromHmd(_sys.GetEyeToHeadTransform(EVREye.Eye_Left));
            f.EyeToHeadR = Pose.FromHmd(_sys.GetEyeToHeadTransform(EVREye.Eye_Right));
            f.IntrL = Intrinsics(EVREye.Eye_Left);
            f.IntrR = Intrinsics(EVREye.Eye_Right);
            return true;
        }

        EyeIntrinsics Intrinsics(EVREye eye)
        {
            float l = 0, r = 0, t = 0, b = 0;
            _sys.GetProjectionRaw(eye, ref l, ref r, ref t, ref b);
            return CameraMath.FromRaw(l, r, t, b);
        }

        public void Shutdown()
        {
            if (_sys != null) Disconnect("Stopped");
        }
    }
}
