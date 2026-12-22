using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace VRMirrorTools
{
    internal static class OpenXrLauncher
    {
        public static int Run(string[] args)
        {
            try
            {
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
                var child=new ProcessStartInfo(exe) { UseShellExecute=false, WorkingDirectory=Path.GetDirectoryName(exe) };
                for (int i=2;i<args.Length;i++) child.ArgumentList.Add(args[i]);
                void Append(string key,string value)
                {
                    child.Environment.TryGetValue(key,out var prior);
                    child.Environment[key]=string.IsNullOrEmpty(prior)?value:prior+";"+value;
                }
                Append("XR_API_LAYER_PATH",layers);
                Append("XR_ENABLE_API_LAYERS","XR_APILAYER_VMT_capture");
                using var process=Process.Start(child);
                return 0;
            }
            catch (Exception ex) { MessageBox.Show(ex.Message,"VMT OpenXR launcher"); return 1; }
        }
    }
}
