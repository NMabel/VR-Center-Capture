using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace VRMirrorTools
{
    internal sealed class UnrealVisualsForm : Form
    {
        readonly Dictionary<string,CheckBox> switches = new();
        readonly NumericUpDown bias = new() { DecimalPlaces=2, Increment=0.25m, Minimum=-5, Maximum=5, Width=92 };
        readonly string path;

        internal UnrealVisualsForm(string settingsPath=null)
        {
            path=settingsPath??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VRMirrorTools","UnrealCamera.ini");
            Text="VMT · Unreal camera";
            Font=new Font("Segoe UI",10f);
            BackColor=StudioTheme.Surface;
            ForeColor=StudioTheme.Text;
            StartPosition=FormStartPosition.CenterScreen;
            FormBorderStyle=FormBorderStyle.FixedDialog;
            MaximizeBox=MinimizeBox=false;
            AutoSize=true;
            AutoSizeMode=AutoSizeMode.GrowAndShrink;
            Padding=new Padding(18,12,18,16);
            HandleCreated+=(_,_)=>StudioTheme.Caption(Handle);
            var stack=new FlowLayoutPanel { FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink,Location=new Point(Padding.Left,Padding.Top) };
            Controls.Add(stack);
            void Note(string text,bool heading=false) => stack.Controls.Add(new Label { Text=text,AutoSize=true,
                MaximumSize=new Size(414,0),Margin=new Padding(3,heading?10:5,3,6),
                ForeColor=heading?StudioTheme.Accent:StudioTheme.Muted,
                Font=heading?new Font(Font,FontStyle.Bold):Font });
            void Toggle(string key,string text) {
                var box=new CheckBox {Name=key,Text=text,Checked=true,AutoSize=true,Margin=new Padding(3,4,3,4)};
                switches.Add(key,box);
                stack.Controls.Add(box);
            }
            Note("Native spectator camera",true);
            Note("Applies to the next manual shot in games with the VMT Unreal probe. Headset and mirror settings stay unchanged.");
            Toggle("Gamma","Display gamma 2.2");
            Toggle("Match","Use supported player camera overrides");
            var row=new FlowLayoutPanel {AutoSize=true,WrapContents=false,Margin=Padding.Empty};
            row.Controls.Add(new Label {Text="Exposure bias (EV)",AutoSize=true,Margin=new Padding(3,6,12,0)});
            row.Controls.Add(bias);
            stack.Controls.Add(row);
            Note("Zero keeps the scene exposure. Some games render HUD elements only in the player view.");
            Note("Scene effects",true);
            Note("Checked effects follow the scene. Clear a box to request a capture-only reduction where supported.");
            Toggle("Bloom","Bloom and lens flares");
            Toggle("Blur","Motion blur and depth of field");
            Toggle("AO","Ambient occlusion");
            Toggle("Reflections","Screen-space reflections");
            Toggle("Grain","Film grain and chromatic aberration");
            var bar=new FlowLayoutPanel {AutoSize=true,WrapContents=false,Margin=new Padding(0,12,0,0)};
            Button ButtonFor(string name,Action action) {
                var b=new Button {Text=name,AutoSize=true,Height=34,Width=122};
                b.Click+=(_,_)=>action();
                bar.Controls.Add(b);
                return b;
            }
            ButtonFor("Defaults",()=>{foreach(var box in switches.Values)box.Checked=true; bias.Value=0;});
            CancelButton=ButtonFor("Cancel",Close);
            AcceptButton=ButtonFor("Save",()=>{
                try { SaveOptions(); Close(); }
                catch(Exception e){MessageBox.Show(this,e.Message,"Cannot save camera settings");}
            });
            stack.Controls.Add(bar);
            StudioTheme.Apply(this);
            if(File.Exists(path)) {
                foreach(var line in File.ReadLines(path)) {
                    var pair=line.Split('=',2);
                    if(pair.Length!=2)continue;
                    if(switches.TryGetValue(pair[0],out var box))box.Checked=pair[1]!="0";
                    if(pair[0]=="Bias" && decimal.TryParse(pair[1],NumberStyles.Float,CultureInfo.InvariantCulture,out decimal value))
                        bias.Value=Math.Clamp(value,bias.Minimum,bias.Maximum);
                }
            }
        }

        internal void SaveOptions()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                File.WriteAllLines(tmp,switches.Select(p=>p.Key+"="+(p.Value.Checked?"1":"0"))
                    .Append("Bias="+bias.Value.ToString(CultureInfo.InvariantCulture)),Encoding.ASCII);
                File.Move(tmp,path,true);
            } finally { if(File.Exists(tmp))File.Delete(tmp); }
        }

        internal static void Open(IWin32Window owner=null)
        {
            try {using var form=new UnrealVisualsForm();form.ShowDialog(owner);}
            catch(Exception e){MessageBox.Show(owner,e.Message,"Unreal camera");}
        }
    }
}
