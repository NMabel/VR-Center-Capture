using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Forms;

namespace VRMirrorTools
{
    internal static class OpenXrLauncher
    {
        internal static string SteamOptions =>
            $"\"{Environment.ProcessPath}\" \"{Path.Combine(AppContext.BaseDirectory,"VRMirrorTools.dll")}\" --steam-openxr %command%";

        internal static string SteamUrl(uint id) => id>0 ? $"steam://run/{id}" :
            throw new ArgumentException("Enter the numeric Steam App ID from the game's store URL.");

        internal static void LaunchSteam(uint id)
        {
            try { using var steam=Process.Start(new ProcessStartInfo(SteamUrl(id)) { UseShellExecute=true }); }
            catch (Exception ex) { MessageBox.Show(ex.Message,"Steam launch"); }
        }

        static readonly string Log = Path.Combine(Path.GetTempPath(),"VMT-OpenXR-launch.txt");
        static DateTime nextCheck;
        static string summary="";
        internal static string LastLaunch(int launchId)
        {
            if (DateTime.UtcNow<nextCheck) return summary;
            nextCheck=DateTime.UtcNow.AddSeconds(2);
            try
            {
                if(!File.Exists(Log) || DateTime.UtcNow-File.GetLastWriteTimeUtc(Log)>TimeSpan.FromHours(6)) return summary="";
                var lines=File.ReadAllLines(Log);
                if(lines.Length<4 || !int.TryParse(lines[0],out int pid)) return summary="";
                summary=$"Last launch · {lines[1]} (PID {pid})\n{lines[2]}\n{lines[3]}";
                if(lines.Length>4 && int.TryParse(lines[4],out var expected))
                    summary+=launchId==expected ? "\nLayer inherited launch settings." :
                        launchId==0 ? "\nNo matching layer signal yet." : "\nDifferent launch ID · possible relaunch.";
                foreach(var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(lines[1])))
                {
                    using (process)
                        if(process.Id!=pid && process.StartTime.ToUniversalTime()>File.GetLastWriteTimeUtc(Log))
                            summary+=$"\nAnother PID {process.Id} detected · possible relaunch. Check layer PID.";
                }
            }
            catch { summary="Launch history unavailable"; }
            return summary;
        }

        internal static string[] Normalize(bool forceProvider,string[] args,out string warning)
        {
            bool Flag(string value,string flag)=>value.Equals(flag,StringComparison.OrdinalIgnoreCase);
            bool Hmd(string a)=>a.StartsWith("-hmd=",StringComparison.OrdinalIgnoreCase);
            bool glued=args.Any(a=>a.Contains("%command%",StringComparison.OrdinalIgnoreCase) ||
                a.EndsWith("-vr",StringComparison.OrdinalIgnoreCase) && !Flag(a,"-vr") && (Hmd(a)||Flag(a,"-nohmd-vr")||Flag(a,"-vr-vr")));
            bool conflict=args.Count(Hmd)>1 || args.Any(a=>Flag(a,"-nohmd")) && args.Any(a=>Hmd(a)||Flag(a,"-vr"));
            warning="";
            if(forceProvider)
            {
                var preserved=args.Where(a=>!Hmd(a) && !Flag(a,"-vr") && !Flag(a,"-nohmd") &&
                    !Flag(a,"-nohmd-vr") && !Flag(a,"-vr-vr")).ToList();
                preserved.Add("-vr"); preserved.Add("-hmd=OpenXR");
                warning=glued ? "fixed missing space after %command%" :
                    conflict ? "removed conflicting HMD flags" : "forced OpenXR";
                return preserved.ToArray();
            }
            if(glued || conflict) throw new ArgumentException("Conflicting HMD flags or malformed Steam option. Keep a space after %command% and only one HMD provider.");
            return args;
        }

        // Only record graphics switches. Game launch arguments can contain login tokens.
        static string SafeArguments(IEnumerable<string> args) => string.Join(" ",args.Select(a=>
            new[]{"-vr","-hmd=OpenXR","-hmd=SteamVR","-hmd=Oculus","-nohmd","--enable-vr","-usehmd","-dx11","-d3d11","-force-d3d11"}
                .Contains(a,StringComparer.OrdinalIgnoreCase) ? a : "[other]"));

        public static int Run(string[] args)
        {
            try
            {
                bool steam=args[0] is "--steam-openxr" or "--steam-openxr-hmd";
                if (steam && (args.Length<2 || args[1]=="%command%"))
                    throw new ArgumentException("Steam did not supply a game executable.");
                string exe;
                if (args.Length>1) exe=Path.GetFullPath(args[1]);
                else
                {
                    using var picker=new OpenFileDialog { Title="Choose a 64-bit OpenXR game (D3D11)", Filter="Executable|*.exe" };
                    if (picker.ShowDialog()!=DialogResult.OK) return 0;
                    exe=picker.FileName;
                }
                string root=AppContext.BaseDirectory;
                string layers=Path.Combine(root,"OpenXR");
                if (!File.Exists(Path.Combine(layers,"VMT.json")) || !File.Exists(Path.Combine(root,"VMTOpenXRLayer.dll")))
                    throw new FileNotFoundException("Install the VMT OpenXR layer and manifest beside the desktop app.");
                var child=new ProcessStartInfo(exe) { UseShellExecute=false, WorkingDirectory=steam ? Environment.CurrentDirectory : Path.GetDirectoryName(exe) };
                if(!File.Exists(exe) && exe.Contains(".exe-",StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Missing space after %command%. Copy the Steam launch option again.");
                var final=Normalize(args[0]=="--steam-openxr-hmd",args.Skip(2).ToArray(),out var warning);
                foreach(var arg in final) child.ArgumentList.Add(arg);
                void Append(string key,string value)
                {
                    child.Environment.TryGetValue(key,out var prior);
                    child.Environment[key]=string.IsNullOrEmpty(prior)?value:prior+";"+value;
                }
                Append("XR_API_LAYER_PATH",layers);
                Append("XR_ENABLE_API_LAYERS","XR_APILAYER_VMT_capture");
                string tag=Random.Shared.Next(1,int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
                child.Environment["VMT_XR_LAUNCH"]=tag;
                using var process=Process.Start(child);
                try { File.WriteAllLines(Log,new[]{process.Id.ToString(),Path.GetFileName(exe),SafeArguments(final),warning,tag}); }
                catch(IOException) { }
                catch(UnauthorizedAccessException) { }
                if (steam)
                {
                    process.WaitForExit();
                    return process.ExitCode;
                }
                return 0;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message,"VMT OpenXR launcher"); return 1; }
        }
    }
}
