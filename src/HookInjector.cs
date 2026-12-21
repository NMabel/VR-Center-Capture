using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VRMirrorTools
{
    /// <summary>
    /// Loads native hook DLLs into another process (SteamVR's vrcompositor.exe
    /// for the raw-eye hook, or any D3D11 game for GameCaptureHook.dll) with
    /// remote LoadLibraryW, so no separate injector step is required.
    /// </summary>
    internal static class HookInjector
    {
        internal const string HookDllName = "VMTHook.dll";
        internal const string GameHookDllName = "GameCaptureHook.dll";
        const string CompositorProcessName = "vrcompositor";

        const uint PROCESS_CREATE_THREAD = 0x0002;
        const uint PROCESS_VM_OPERATION = 0x0008;
        const uint PROCESS_VM_WRITE = 0x0020;
        const uint PROCESS_VM_READ = 0x0010;
        const uint PROCESS_QUERY_INFORMATION = 0x0400;
        const uint MEM_COMMIT = 0x1000;
        const uint MEM_RESERVE = 0x2000;
        const uint PAGE_READWRITE = 0x04;
        const uint MEM_RELEASE = 0x8000;
        const uint WAIT_OBJECT_0 = 0x00000000;
        const uint WAIT_TIMEOUT = 0x00000102;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint allocationType, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr written);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint freeType);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr threadAttributes, UIntPtr stackSize,
            IntPtr startAddress, IntPtr parameter, uint creationFlags, out uint threadId);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern IntPtr GetModuleHandleW(string moduleName);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string procName);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        static readonly string[] VrRuntimeModules =
        {
            "vrclient_x64.dll", "vrclient.dll", "openvr_api.dll", "openxr_loader.dll", "steamxr_win64.dll"
        };
        static readonly HashSet<string> NonGameProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "vrcompositor", "vrserver", "vrmonitor", "vroverlay", "vrdashboard", "vrdriver",
            "vrwebhelper", "vrstartup", "vrpathreg", "vrsetup",
            "steam", "steamservice", "steamwebhelper", "gameoverlayui", "fpsvr", "vrcx",
            "explorer", "searchhost", "startmenuexperiencehost", "textinputhost",
            "applicationframehost", "shellexperiencehost", "dwm", "taskmgr",
            "chrome", "msedge", "firefox", "brave", "opera", "iexplore",
            "code", "devenv", "rider64", "unity", "unrealeditor",
            "windowsterminal", "powershell", "pwsh", "cmd", "conhost", "dotnet", "vrmirrortools"
        };

        static bool IsRuntimeHelperPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.IndexOf(@"\steamapps\common\steamvr\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf(@"\steamvr\bin\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf(@"\steam\bin\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf(@"\fpsvr\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   path.IndexOf(@"\vrcx\", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static Action<string> Log;
        static string _lastReport;

        static void Report(string message)
        {
            if (message == _lastReport) return;
            _lastReport = message;
            Log?.Invoke(message);
        }

        internal static string FindDll(string dllName)
        {
            string bundled = Path.Combine(AppContext.BaseDirectory, dllName);
            if (File.Exists(bundled)) return bundled;
            // Developer convenience: running straight from bin\... before the copy step.
            string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
                "CompositorHook", "build", "Release", dllName));
            return File.Exists(repo) ? repo : bundled;
        }

        internal static IntPtr ResolveLoadLibrary()
        {
            IntPtr kernel32 = GetModuleHandleW("kernel32.dll");
            return kernel32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(kernel32, "LoadLibraryW");
        }

        /// <summary>Finds the running SteamVR compositor process.</summary>
        public static bool TryGetCompositorPid(out int pid)
        {
            foreach (var process in Process.GetProcessesByName(CompositorProcessName))
            {
                using (process)
                {
                    try
                    {
                        if (!process.HasExited && process.Id != 0)
                        {
                            pid = process.Id;
                            return true;
                        }
                    }
                    catch { }
                }
            }
            pid = 0;
            return false;
        }

        /// <summary>Finds a running process by image name (with or without ".exe").</summary>
        public static bool TryGetPidByName(string processName, out int pid)
        {
            pid = 0;
            if (string.IsNullOrWhiteSpace(processName)) return false;
            string name = processName.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (!process.HasExited && process.Id != 0)
                        {
                            pid = process.Id;
                            return true;
                        }
                    }
                    catch { }
                }
            }
            return false;
        }

        /// <summary>True when the named module is already loaded in the target process.</summary>
        public static bool IsModuleLoaded(int pid, string moduleName)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                foreach (ProcessModule module in process.Modules)
                {
                    if (string.Equals(module.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>True when the process is still running.</summary>
        public static bool IsProcessAlive(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch { return false; }
        }

        static int GetForegroundPid()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return 0;
                GetWindowThreadProcessId(hwnd, out uint pid);
                return (int)pid;
            }
            catch { return 0; }
        }

        static bool InspectProcess(Process process, out bool hasD3D11, out bool hasVrModule)
        {
            hasD3D11 = false;
            hasVrModule = false;
            try
            {
                foreach (ProcessModule module in process.Modules)
                {
                    string name = module.ModuleName;
                    if (string.Equals(name, "d3d11.dll", StringComparison.OrdinalIgnoreCase)) hasD3D11 = true;
                    else
                    {
                        foreach (string vr in VrRuntimeModules)
                            if (string.Equals(name, vr, StringComparison.OrdinalIgnoreCase)) { hasVrModule = true; break; }
                    }
                }
            }
            catch { }
            return hasD3D11;
        }

        /// <summary>
        /// Finds a likely running D3D11 VR game to attach the capture hook to.
        /// Uses the OpenVR scene PID when known, otherwise scans processes that
        /// loaded both D3D11 and a VR runtime module (or the foreground D3D11 app).
        /// </summary>
        public static bool TryFindGameProcess(int preferredScenePid, out int pid, out string description)
        {
            pid = 0;
            description = "";
            int self = Environment.ProcessId;

            if (preferredScenePid > 0 && preferredScenePid != self && IsProcessAlive(preferredScenePid))
            {
                pid = preferredScenePid;
                description = "OpenVR scene PID " + preferredScenePid;
                return true;
            }

            int foreground = GetForegroundPid();
            int bestScore = 0;
            string bestDesc = "";
            Process[] processes;
            try { processes = Process.GetProcesses(); }
            catch { return false; }

            foreach (Process process in processes)
            {
                using (process)
                {
                    int candidatePid = process.Id;
                    if (candidatePid == self || candidatePid <= 0) continue;
                    string name;
                    try { name = process.ProcessName; } catch { continue; }
                    if (NonGameProcesses.Contains(name)) continue;

                    bool isForeground = candidatePid == foreground;
                    try
                    {
                        // Every VR game has a window; skip headless system/background processes.
                        if (process.MainWindowHandle == IntPtr.Zero && !isForeground) continue;
                        if (process.HasExited) continue;
                    }
                    catch { continue; }

                    if (!InspectProcess(process, out bool hasD3D11, out bool hasVrModule)) continue;
                    if (!hasD3D11) continue; // InspectProcess returns true only when d3d11.dll is loaded.
                    try { if (IsRuntimeHelperPath(process.MainModule?.FileName ?? "")) continue; } catch { }

                    bool hasWindowTitle = false;
                    try { hasWindowTitle = !string.IsNullOrWhiteSpace(process.MainWindowTitle); } catch { }
                    bool hasWindow = false;
                    try { hasWindow = process.MainWindowHandle != IntPtr.Zero; } catch { }

                    int score = 0;
                    if (hasVrModule) score += 100;
                    if (isForeground) score += 40;
                    if (hasWindowTitle) score += 15;
                    if (hasWindow) score += 10;
                    // A foreground D3D11 window is a reasonable last-resort target even
                    // when the runtime module name is unknown; avoid background apps.
                    if (!hasVrModule && !(isForeground && hasWindow && hasWindowTitle)) continue;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        pid = candidatePid;
                        bestDesc = name + " (PID " + candidatePid + (isForeground ? ", foreground" : "") +
                                  (hasVrModule ? ", VR runtime" : "") + ")";
                    }
                }
            }
            if (pid != 0)
            {
                description = bestDesc;
                return true;
            }
            return false;
        }

        /// <summary>True when VMTHook.dll is already loaded in the target process.</summary>
        public static bool IsHookLoaded(int pid) => IsModuleLoaded(pid, HookDllName);

        static bool InjectModule(int pid, string dllName, out string error)
        {
            error = "";
            if (IsModuleLoaded(pid, dllName))
            {
                Report(dllName + " is already loaded in PID " + pid);
                return true;
            }

            string dllPath = FindDll(dllName);
            if (!File.Exists(dllPath))
            {
                error = dllName + " was not found next to the application.";
                Report(error);
                return false;
            }

            IntPtr process = OpenProcess(
                PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ | PROCESS_QUERY_INFORMATION,
                false, pid);
            if (process == IntPtr.Zero)
            {
                error = "Could not open target process (PID " + pid + ", error " + Marshal.GetLastWin32Error() +
                        "). Run VR Mirror Tools at the same elevation as the game/SteamVR (try Administrator).";
                Report(error);
                return false;
            }

            IntPtr remoteMemory = IntPtr.Zero;
            IntPtr thread = IntPtr.Zero;
            try
            {
                byte[] pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
                remoteMemory = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)(uint)pathBytes.Length, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                if (remoteMemory == IntPtr.Zero)
                {
                    error = "Could not allocate memory in the target process (PID " + pid + ", error " + Marshal.GetLastWin32Error() + ").";
                    Report(error);
                    return false;
                }

                if (!WriteProcessMemory(process, remoteMemory, pathBytes, (UIntPtr)(uint)pathBytes.Length, out _))
                {
                    error = "Could not write the hook path into the target process (error " + Marshal.GetLastWin32Error() + ").";
                    Report(error);
                    return false;
                }

                IntPtr loadLibrary = ResolveLoadLibrary();
                if (loadLibrary == IntPtr.Zero)
                {
                    error = "Could not resolve LoadLibraryW.";
                    Report(error);
                    return false;
                }

                Report("Attaching " + dllName + " to PID " + pid + " from " + dllPath);
                thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero, loadLibrary, remoteMemory, 0, out _);
                if (thread == IntPtr.Zero)
                {
                    error = "Could not start the hook loader thread (error " + Marshal.GetLastWin32Error() + ").";
                    Report(error);
                    return false;
                }

                uint wait = WaitForSingleObject(thread, 5000);
                if (wait == WAIT_TIMEOUT)
                {
                    error = "Timed out waiting for the hook to load.";
                    Report(error);
                    return false;
                }
                if (wait != WAIT_OBJECT_0 || !GetExitCodeThread(thread, out uint exitCode))
                {
                    error = "Could not read the hook loader result.";
                    Report(error);
                    return false;
                }
                if (exitCode == 0 || !IsModuleLoaded(pid, dllName))
                {
                    error = "The target process did not load " + dllName + ".";
                    Report(error);
                    return false;
                }

                Report(dllName + " attached to PID " + pid);
                return true;
            }
            finally
            {
                if (thread != IntPtr.Zero) CloseHandle(thread);
                if (remoteMemory != IntPtr.Zero) VirtualFreeEx(process, remoteMemory, UIntPtr.Zero, MEM_RELEASE);
                CloseHandle(process);
            }
        }

        /// <summary>
        /// Ensures VMTHook.dll is loaded in vrcompositor.exe. Safe to call repeatedly.
        /// Returns true when the hook is loaded (or was already loaded).
        /// </summary>
        public static bool EnsureInjected(int pid, out string error) =>
            InjectModule(pid, HookDllName, out error);

        /// <summary>
        /// Ensures GameCaptureHook.dll is loaded in the given game process. Safe to call repeatedly.
        /// Returns true when the hook is loaded (or was already loaded).
        /// </summary>
        public static bool EnsureGameInjected(int pid, out string error) =>
            InjectModule(pid, GameHookDllName, out error);
    }
}
